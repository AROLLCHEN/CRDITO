namespace Lcsc2Ad.Core.Power;

public enum Topology { Buck, Boost, Inverting }

public sealed record PowerStage(Topology Mode, double Vin, double Vo, double Io, double FrequencyKhz,
    double CurrentRipplePercent, double VoltageRipplePercent, double EsrMilliOhms = 0)
{
    public sealed record Step(string Label, string Formula, string Substitution, double Value, string Unit)
    {
        public string Result => $"{Value:G6} {Unit}";
    }

    public Step[] Calculate()
    {
        var buck = Mode == Topology.Buck;
        var boost = Mode == Topology.Boost;
        if (!Enum.IsDefined(Mode) || new[] { Vin, Vo, Io, FrequencyKhz, CurrentRipplePercent, VoltageRipplePercent }
            .Any(x => !double.IsFinite(x) || x <= 0))
            throw new ArgumentException("请填写正数，反相输出电压填绝对值。");
        if (buck && Vin <= Vo) throw new ArgumentException("降压要求输入电压高于输出电压。");
        if (boost && Vin >= Vo) throw new ArgumentException("升压要求输入电压低于输出电压。");
        if (CurrentRipplePercent >= 200 || VoltageRipplePercent >= 100)
            throw new ArgumentException("连续导通要求电流纹波小于 200%，电压纹波须小于 100%。");

        if (!double.IsFinite(EsrMilliOhms) || EsrMilliOhms < 0)
            throw new ArgumentException("输出电容 ESR 必须为非负数。");
        var d = buck ? Vo / Vin : boost ? 1 - Vin / Vo : Vo / (Vin + Vo);
        var f = FrequencyKhz * 1000;
        var il = buck ? Io : Io / (1 - d);
        var di = il * CurrentRipplePercent / 100;
        var dv = Vo * VoltageRipplePercent / 100;
        var on = buck ? Vin - Vo : Vin;
        var l = on * d / (f * di);
        var peak = il + di / 2;
        var valley = il - di / 2;
        var rms = Math.Sqrt(il * il + di * di / 12);
        // When the off-time current crosses Io, the positive charge is triangular.
        var crossing = !buck && valley < Io;
        var charge = buck ? di / (8 * f) : crossing
            ? (peak - Io) * (peak - Io) * (1 - d) / (2 * di * f) : Io * d / f;
        // Conservative sum of peak-to-peak contributions. Boost and inverting
        // outputs switch between -Io and Ipk - Io at the capacitor.
        var capacitorSwing = buck ? di : peak;
        var esrMv = capacitorSwing * EsrMilliOhms;
        var budgetMv = dv * 1000 - esrMv;
        if (budgetMv <= 0)
            throw new ArgumentException($"ESR 纹波 {esrMv:G6} mV 已达到或超过目标 {dv * 1000:G6} mV。按保守估算，请将等效 ESR 降至 {dv * 1000 / capacitorSwing:G6} mΩ 以下。");
        Step[] steps =
        [
            new("输出功率", "Pₒ = |Vₒ| × Iₒ", $"{Vo} × {Io}", Vo * Io, "W"),
            new("输入平均电流", "Iᵢₙ = Pₒ / Vᵢₙ", $"{Vo * Io:G6} / {Vin}", Vo * Io / Vin, "A"),
            new("占空比", buck ? "D = |Vₒ| / Vᵢₙ" : boost ? "D = 1 − Vᵢₙ / |Vₒ|" : "D = |Vₒ| / (Vᵢₙ + |Vₒ|)",
                buck ? $"{Vo} / {Vin}" : boost ? $"1 − {Vin} / {Vo}" : $"{Vo} / ({Vin} + {Vo})", d, ""),
            new("开通时间", "t_on = D / f", $"{d:G6} / {f} × 10⁶", d / f * 1e6, "µs"),
            new("电感平均电流", buck ? "I_L = Iₒ" : "I_L = Iₒ / (1 − D)", buck ? $"{Io}" : $"{Io} / (1 − {d:G6})", il, "A"),
            new("电流纹波峰峰值", "ΔI = I_L × rᵢ", $"{il:G6} × {CurrentRipplePercent}%", di, "A"),
            new("电感下限", buck ? "L = (Vᵢₙ − |Vₒ|) × D / (f × ΔI)" : "L = Vᵢₙ × D / (f × ΔI)",
                $"{on:G6} × {d:G6} / ({f} × {di:G6}) × 10⁶", l * 1e6, "µH"),
            new("电感峰值电流", "I_pk = I_L + ΔI / 2", $"{il:G6} + {di:G6} / 2", peak, "A"),
            new("电感谷值电流", "I_min = I_L − ΔI / 2", $"{il:G6} − {di:G6} / 2", valley, "A"),
            new("电感有效电流", "I_rms = √(I_L² + ΔI² / 12)", $"√({il:G6}² + {di:G6}² / 12)", rms, "A"),
            new("允许输出纹波", "ΔV = |Vₒ| × rᵥ", $"{Vo} × {VoltageRipplePercent}% × 1000", dv * 1000, "mV"),
            new("电容充放电量", buck ? "ΔQ = ΔI / (8f)" : crossing ? "ΔQ = (I_pk − Iₒ)²(1 − D) / (2ΔI f)" : "ΔQ = Iₒ D / f",
                (buck ? $"{di:G6} / (8 × {f})" : crossing ? $"({peak:G6} − {Io})² × (1 − {d:G6}) / (2 × {di:G6} × {f})" : $"{Io} × {d:G6} / {f}") + " × 10⁶", charge * 1e6, "µC"),
            new("ESR 纹波峰峰值", buck ? "ΔV_ESR = ΔI × R_ESR" : "ΔV_ESR = I_pk × R_ESR",
                $"{capacitorSwing:G6} × {EsrMilliOhms}", esrMv, "mV"),
            new("充放电纹波预算", "ΔV_C = ΔV − ΔV_ESR", $"{dv * 1000:G6} − {esrMv:G6}", budgetMv, "mV"),
            new("输出有效电容下限（保守估算）", "Cₒ = ΔQ / ΔV_C", $"{charge * 1e6:G6} µC / {budgetMv / 1000:G6} V", charge / budgetMv * 1e9, "µF"),
            new("开关管理想阻断电压", buck ? "V_DS = Vᵢₙ" : boost ? "V_DS = |Vₒ|" : "V_DS = Vᵢₙ + |Vₒ|",
                buck ? $"{Vin}" : boost ? $"{Vo}" : $"{Vin} + {Vo}", buck ? Vin : boost ? Vo : Vin + Vo, "V")
        ];
        if (d >= 1 || steps.Any(s => !double.IsFinite(s.Value) || s.Value < 0 ||
            (s.Value == 0 && s != steps[12])))
            throw new ArgumentException("参数超出计算范围，请检查数值和单位。");
        return steps;
    }
}

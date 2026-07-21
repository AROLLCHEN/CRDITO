using Lcsc2Ad.Core.Models;

namespace Lcsc2Ad.Core.Validation;

public enum ValidationSeverity
{
    Info,
    Warning,
    Error,
    Fatal
}

public sealed record ValidationIssue(string Code, ValidationSeverity Severity, string Message, string? ObjectId = null);

public sealed record ValidationResult(IReadOnlyList<ValidationIssue> Issues)
{
    public bool CanImport => Issues.All(issue => issue.Severity < ValidationSeverity.Error);
    public int ErrorCount => Issues.Count(issue => issue.Severity >= ValidationSeverity.Error);
    public int WarningCount => Issues.Count(issue => issue.Severity == ValidationSeverity.Warning);
}

public static class ModelValidator
{
    public static ValidationResult Validate(ComponentRecord component)
    {
        ArgumentNullException.ThrowIfNull(component);
        var issues = new List<ValidationIssue>();
        if (component.Symbol is null)
        {
            issues.Add(new("E_MODEL_UNAVAILABLE", ValidationSeverity.Fatal, "器件没有原理图符号。"));
        }

        if (component.Footprint is null)
        {
            issues.Add(new("E_MODEL_UNAVAILABLE", ValidationSeverity.Fatal, "器件没有 PCB 封装。"));
        }

        if (component.Symbol is null || component.Footprint is null)
        {
            return new ValidationResult(issues);
        }

        AddDuplicates(
            component.Symbol.Pins.Select(pin => pin.Number),
            "E_VALIDATE_PIN_DUPLICATE",
            "重复引脚编号",
            issues);
        AddDuplicates(
            component.Footprint.Pads.Where(pad => !pad.IsMechanical).Select(pad => pad.Number),
            "E_VALIDATE_PAD_DUPLICATE",
            "重复焊盘编号",
            issues);

        var pinNumbers = component.Symbol.Pins.Select(pin => pin.Number).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var padNumbers = component.Footprint.Pads.Where(pad => !pad.IsMechanical).Select(pad => pad.Number).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var missing in pinNumbers.Except(padNumbers, StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
        {
            issues.Add(new("E_VALIDATE_PIN_PAD_MISMATCH", ValidationSeverity.Error, $"引脚 {missing} 没有对应焊盘。", missing));
        }

        foreach (var missing in padNumbers.Except(pinNumbers, StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
        {
            issues.Add(new("E_VALIDATE_PIN_PAD_MISMATCH", ValidationSeverity.Error, $"焊盘 {missing} 没有对应引脚。", missing));
        }

        foreach (var pad in component.Footprint.Pads)
        {
            if (pad.Size.Width <= 0 || pad.Size.Height <= 0)
            {
                issues.Add(new("E_VALIDATE_GEOMETRY", ValidationSeverity.Fatal, $"焊盘 {pad.Number} 尺寸必须大于零。", pad.Number));
            }

            if (pad.Kind is PadKind.ThroughHole or PadKind.NonPlatedThroughHole &&
                (pad.HoleSize is null || pad.HoleSize.Value.Width <= 0 || pad.HoleSize.Value.Height <= 0))
            {
                issues.Add(new("E_VALIDATE_GEOMETRY", ValidationSeverity.Error, $"通孔焊盘 {pad.Number} 缺少有效孔尺寸。", pad.Number));
            }
        }

        if (component.Symbol.UnitCount < 1 || component.Symbol.Pins.Any(pin => pin.UnitIndex < 1 || pin.UnitIndex > component.Symbol.UnitCount))
        {
            issues.Add(new("E_VALIDATE_GEOMETRY", ValidationSeverity.Error, "符号单元编号超出有效范围。"));
        }

        if (issues.Count == 0)
        {
            issues.Add(new("MODEL_VALID", ValidationSeverity.Info, "模型校验通过。"));
        }

        return new ValidationResult(issues);
    }

    private static void AddDuplicates(
        IEnumerable<string> values,
        string code,
        string message,
        ICollection<ValidationIssue> issues)
    {
        foreach (var duplicate in values.GroupBy(value => value, StringComparer.OrdinalIgnoreCase).Where(group => group.Count() > 1))
        {
            issues.Add(new(code, ValidationSeverity.Error, $"{message}：{duplicate.Key}。", duplicate.Key));
        }
    }
}

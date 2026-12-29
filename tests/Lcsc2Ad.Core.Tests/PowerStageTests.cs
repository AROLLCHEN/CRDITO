using Lcsc2Ad.Core.Power;
using Xunit;

namespace Lcsc2Ad.Core.Tests;

public class PowerStageTests
{
    [Theory]
    // 0.4 A / (8 × 500 kHz × 60 mV) = 1.6667 µF
    [InlineData(Topology.Buck, 12, 6, 15, 1.66666667, 2.2, 12)]
    [InlineData(Topology.Boost, 6, 12, 7.5, 16.66666667, 4.4, 12)]
    [InlineData(Topology.Inverting, 6, 6, 7.5, 33.33333333, 4.4, 12)]
    public void HalfDuty(Topology mode, double input, double output, double l, double c, double peak, double stress)
    {
        var steps = new PowerStage(mode,input,output,2,500,20,1).Calculate();
        Assert.Equal(0.5, steps[2].Value);
        Assert.Equal(l, steps[6].Value, 6);
        Assert.Equal(c, steps[14].Value, 6);
        Assert.Equal(peak, steps[7].Value, 6);
        Assert.Equal(stress, steps[15].Value);
    }

    [Fact]
    public void BoostUsesTriangularChargeWhenValleyBelowLoad()
    {
        var steps = new PowerStage(Topology.Boost,9,10,0.9,100,40,1).Calculate();
        Assert.Equal(10.125, steps[14].Value, 6);
    }

    [Theory]
    [InlineData(Topology.Buck,12,6,4,56,0.1)]
    [InlineData(Topology.Boost,6,12,44,76,2)]
    [InlineData(Topology.Inverting,6,6,44,16,2)]
    public void EsrBudget(Topology mode,double input,double output,double ripple,double remaining,double microC)
    {
        var steps = new PowerStage(mode,input,output,2,500,20,1,10).Calculate();
        Assert.Equal(ripple, steps[12].Value, 6);
        Assert.Equal(remaining, steps[13].Value, 6);
        Assert.Equal(microC * 1000 / remaining, steps[14].Value, 6);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(150)]
    [InlineData(151)]
    [InlineData(double.NaN)]
    public void RejectsInvalidEsr(double esr) =>
        Assert.Throws<ArgumentException>(() => new PowerStage(Topology.Buck,12,6,2,500,20,1,esr).Calculate());

    [Theory]
    [InlineData(12,12,30)]
    [InlineData(5,12,30)]
    [InlineData(12,5,200)]
    [InlineData(double.NaN,5,30)]
    public void RejectsInvalidBuck(double vin,double vo,double ripple) =>
        Assert.Throws<ArgumentException>(() => new PowerStage(Topology.Buck,vin,vo,2,500,ripple,1).Calculate());
}

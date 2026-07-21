using Lcsc2Ad.Core.Models;
using Lcsc2Ad.ModelConversion;

namespace Lcsc2Ad.Conversion.Tests;

public sealed class CoordinateConverterTests
{
    [Fact]
    public void MillimeterPoint_ConvertsToMicrometersAndInvertsY()
    {
        var result = CoordinateConverter.ConvertPoint(new SourcePoint(1.25, -2.5), new SourceCoordinateSystem(SourceUnit.Millimeter, InvertYAxis: true));
        Assert.Equal(new PointUm(1_250, 2_500), result);
    }

    [Fact]
    public void MilPoint_UsesExactScale()
    {
        var result = CoordinateConverter.ConvertPoint(new SourcePoint(100, 10), new SourceCoordinateSystem(SourceUnit.Mil));
        Assert.Equal(new PointUm(2_540, 254), result);
    }

    [Theory]
    [InlineData(90, true, 270)]
    [InlineData(450, false, 90)]
    [InlineData(-10, false, 350)]
    public void Angle_IsNormalized(double input, bool clockwise, double expected)
    {
        Assert.Equal(expected, CoordinateConverter.ConvertAngle(input, new SourceCoordinateSystem(SourceUnit.Micrometer, ClockwiseAngles: clockwise)));
    }
}

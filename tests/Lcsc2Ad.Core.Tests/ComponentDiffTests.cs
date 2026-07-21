using Lcsc2Ad.Core.Models;
using Lcsc2Ad.Core.Versioning;
using Lcsc2Ad.Providers.Models;

namespace Lcsc2Ad.Core.Tests;

public sealed class ComponentDiffTests
{
    private readonly ComponentRecord _original = MockComponentFactory.Create0603Resistor();

    [Fact]
    public void IdenticalComponent_HasNoChanges()
    {
        var result = ComponentDiffService.Compare(_original, _original);
        Assert.True(result.IsIdentical);
        Assert.Equal(ComponentChangeKind.None, result.HighestImpact);
    }

    [Fact]
    public void SupplyChange_IsClassifiedSeparately()
    {
        var result = ComponentDiffService.Compare(_original, _original with { Stock = _original.Stock + 1 });
        Assert.Equal(ComponentChangeKind.SupplyOnly, result.HighestImpact);
        Assert.Single(result.Changes);
    }

    [Fact]
    public void MetadataAndGraphicsChanges_AreBothReported()
    {
        var pins = _original.Symbol!.Pins.ToArray();
        pins[0] = pins[0] with { ConnectionPoint = pins[0].ConnectionPoint with { X = pins[0].ConnectionPoint.X + 1_000 } };
        var current = _original with { Description = "updated", Symbol = _original.Symbol with { Pins = pins } };

        var result = ComponentDiffService.Compare(_original, current);

        Assert.Contains(result.Changes, change => change.Kind == ComponentChangeKind.MetadataOnly);
        Assert.Contains(result.Changes, change => change.Kind == ComponentChangeKind.GraphicsChanged);
        Assert.Equal(ComponentChangeKind.GraphicsChanged, result.HighestImpact);
    }

    [Fact]
    public void PinNumberChange_IsBreaking()
    {
        var pins = _original.Symbol!.Pins.ToArray();
        pins[0] = pins[0] with { Number = "99" };
        var result = ComponentDiffService.Compare(_original, _original with { Symbol = _original.Symbol with { Pins = pins } });
        Assert.True(result.HasBreakingChange);
        Assert.Equal(ComponentChangeKind.BreakingChange, result.HighestImpact);
    }

    [Fact]
    public void PinElectricalTypeChange_RequiresMappingReview()
    {
        var pins = _original.Symbol!.Pins.ToArray();
        pins[0] = pins[0] with { ElectricalType = PinElectricalType.Input };
        var result = ComponentDiffService.Compare(_original, _original with { Symbol = _original.Symbol with { Pins = pins } });
        Assert.Contains(result.Changes, change => change.Kind == ComponentChangeKind.PinMappingChanged);
        Assert.True(result.HasBreakingChange);
    }

    [Theory]
    [InlineData(ImportConflictPolicy.Skip, ConflictDisposition.Skip)]
    [InlineData(ImportConflictPolicy.CreateNewVersion, ConflictDisposition.Proceed)]
    [InlineData(ImportConflictPolicy.CompareThenDecide, ConflictDisposition.RequiresUserDecision)]
    public void NonBreakingDifference_UsesSelectedPolicy(ImportConflictPolicy policy, ConflictDisposition expected)
    {
        var difference = ComponentDiffService.Compare(_original, _original with { Description = "updated" });
        var result = ImportConflictPolicyEvaluator.Evaluate(policy, difference);
        Assert.Equal(expected, result.Disposition);
    }

    [Fact]
    public void MetadataOnly_BlocksGraphicsChanges()
    {
        var footprint = _original.Footprint! with { Origin = new PointUm(100, 0) };
        var difference = ComponentDiffService.Compare(_original, _original with { Footprint = footprint });
        var result = ImportConflictPolicyEvaluator.Evaluate(ImportConflictPolicy.MetadataOnly, difference);
        Assert.Equal(ConflictDisposition.Blocked, result.Disposition);
        Assert.Equal("E_IMPORT_METADATA_ONLY_GRAPHICS", result.Code);
    }

    [Fact]
    public void Overwrite_BlocksBreakingChangeUntilExplicitApproval()
    {
        var pins = _original.Symbol!.Pins.ToArray();
        pins[0] = pins[0] with { Number = "99" };
        var difference = ComponentDiffService.Compare(_original, _original with { Symbol = _original.Symbol with { Pins = pins } });

        var blocked = ImportConflictPolicyEvaluator.Evaluate(ImportConflictPolicy.Overwrite, difference);
        var approved = ImportConflictPolicyEvaluator.Evaluate(ImportConflictPolicy.Overwrite, difference, breakingChangeExplicitlyApproved: true);

        Assert.Equal(ConflictDisposition.Blocked, blocked.Disposition);
        Assert.Equal(ConflictDisposition.Proceed, approved.Disposition);
    }
}

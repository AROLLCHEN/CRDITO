using Lcsc2Ad.Persistence;

namespace Lcsc2Ad.Persistence.Tests;

public class ProjectDestinationTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UnconfiguredProjectsShareMasterAndExplicitExportOnlyRebindsOne(bool capture)
    {
        var root=Path.GetFullPath("Master");
        var a=Path.GetFullPath("a"+(capture?".dsn":".PrjPcb"));
        var b=Path.GetFullPath("b"+(capture?".dsn":".PrjPcb"));
        var legacy=new ProjectLibraries(a,"legacy",CaptureOutput:"other-project");
        var first=ProjectLibraries.Resolve([legacy],a,root,capture);
        var other=ProjectLibraries.Resolve([legacy],b,root,capture);
        Assert.Equal(first with {Project=b},other);
        Assert.StartsWith(root,capture ? other.CaptureOutput : other.Pcb);
        var chosen=ProjectLibraries.At(a,Path.GetFullPath("Project"),capture);
        var profiles=chosen.ReplaceIn([legacy]);
        Assert.Equal(chosen,ProjectLibraries.Resolve(profiles,a,root,capture));
        Assert.Equal(other,ProjectLibraries.Resolve(profiles,b,root,capture));
    }
}

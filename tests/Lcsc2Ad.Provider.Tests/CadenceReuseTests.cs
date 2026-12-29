using Lcsc2Ad.Providers.Models;

namespace Lcsc2Ad.Provider.Tests;

public class CadenceReuseTests
{
    [Fact]
    public void ReuseRequiresSameRecipeAndUnmodifiedFile()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var reuse = new CadenceReuse(dir.FullName);
            var pad = Path.Combine(dir.FullName, "common.pad");
            File.WriteAllText(pad, "original");
            Assert.False(reuse.Matches(pad, "round"));
            reuse.Remember(pad, "round", pad);
            Assert.True(reuse.Matches(pad, "round"));
            Assert.False(reuse.Matches(pad, "square"));
            File.WriteAllText(pad, "modified");
            Assert.False(reuse.Matches(pad, "round"));
        }
        finally { dir.Delete(true); }
    }
}

using Lcsc2Ad.Providers.Models;

namespace Lcsc2Ad.Provider.Tests;

public class CadenceReuseTests
{
    [Fact]
    public void UpgradeOnlyVerifiedFlatPairsAndPreserveTheirNames()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var reuse = new CadenceReuse(dir.CreateSubdirectory("receipts").FullName);
            var build = dir.CreateSubdirectory("build").FullName;
            var stem = Path.Combine(dir.FullName, "器件 1");
            foreach (var ext in new[] { ".dra", ".psm" })
            {
                File.WriteAllText(stem + ext, "flat");
                File.WriteAllText(Path.Combine(build, "器件 1" + ext), "model" + ext);
                reuse.Remember(stem + ext, "old", stem + ext);
            }
            Assert.True(reuse.CanUpgrade(stem, "old"));
            Assert.False(reuse.CanUpgrade(stem, "another geometry"));
            File.WriteAllText(stem + ".psm", "edited");
            Assert.Throws<IOException>(() => reuse.UpgradePair(stem, "old", build, "new"));
            Assert.Equal("edited", File.ReadAllText(stem + ".psm"));
            Assert.Equal("flat", File.ReadAllText(stem + ".dra"));
            File.WriteAllText(stem + ".psm", "flat");
            reuse.UpgradePair(stem, "old", build, "new");
            Assert.True(reuse.Matches(stem + ".dra", "new"));
            Assert.True(reuse.Matches(stem + ".psm", "new"));
            Assert.False(reuse.CanUpgrade(stem, "old"));
            Assert.Equal(2, Directory.GetFiles(dir.FullName).Length);
        }
        finally { dir.Delete(true); }
    }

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

using Lcsc2Ad.Core.Providers;
using Lcsc2Ad.Providers.Models;

namespace Lcsc2Ad.Provider.Tests;

public sealed class MockMetadataProviderTests
{
    [Theory]
    [InlineData("0603")]
    [InlineData("RC0603FR-0710KL")]
    [InlineData("C-MOCK-0603-R")]
    public async Task Search_FindsResistor(string query)
    {
        var provider = new MockMetadataProvider();
        var result = await provider.SearchAsync(new SearchQuery(query), CancellationToken.None);
        var component = Assert.Single(result.Items);
        Assert.Equal("0603", component.PackageName);
        Assert.NotNull(component.Symbol);
        Assert.NotNull(component.Footprint);
    }

    [Fact]
    public async Task Search_UnknownText_ReturnsEmpty()
    {
        var provider = new MockMetadataProvider();
        var result = await provider.SearchAsync(new SearchQuery("not-a-real-part"), CancellationToken.None);
        Assert.Empty(result.Items);
    }

    [Fact]
    public async Task EmptySearch_ReturnsAllTenGoldenComponents()
    {
        var provider = new MockMetadataProvider();
        var result = await provider.SearchAsync(new SearchQuery(string.Empty, HasEdaModelOnly: true), CancellationToken.None);
        Assert.Equal(10, result.Items.Count);
        Assert.Equal(10, result.Items.Select(item => item.SourcePartId).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Theory]
    [InlineData("0402 capacitor", "C-MOCK-0402-C")]
    [InlineData("SOT-23 transistor", "C-MOCK-SOT23-Q")]
    [InlineData("QFN-32 exposed pad IC", "C-MOCK-QFN32-IC")]
    [InlineData("USB Type-C connector", "C-MOCK-USBC")]
    [InlineData("multi-part operational amplifier", "C-MOCK-QUAD-OPAMP")]
    [InlineData("connector with slotted holes", "C-MOCK-SLOT-CONN")]
    public async Task Search_FindsComplexMockByEnglishName(string query, string expectedId)
    {
        var provider = new MockMetadataProvider();
        var result = await provider.SearchAsync(new SearchQuery(query), CancellationToken.None);
        Assert.Equal(expectedId, Assert.Single(result.Items).SourcePartId);
    }
}

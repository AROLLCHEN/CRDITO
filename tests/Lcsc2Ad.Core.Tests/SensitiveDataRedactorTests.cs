using Lcsc2Ad.Core.Diagnostics;

namespace Lcsc2Ad.Core.Tests;

public sealed class SensitiveDataRedactorTests
{
    [Fact]
    public void Redact_RemovesQueryJsonAndBearerSecrets()
    {
        const string input = "key=abc&signature=def {\"secret\":\"ghi\"} Authorization: Bearer token-value";
        var result = SensitiveDataRedactor.Redact(input);
        Assert.DoesNotContain("abc", result, StringComparison.Ordinal);
        Assert.DoesNotContain("def", result, StringComparison.Ordinal);
        Assert.DoesNotContain("ghi", result, StringComparison.Ordinal);
        Assert.DoesNotContain("token-value", result, StringComparison.Ordinal);
        Assert.Contains("***", result, StringComparison.Ordinal);
    }

    [Fact]
    public void RedactProperties_UsesNameBasedProtection()
    {
        var result = SensitiveDataRedactor.RedactProperties(new Dictionary<string, object?>
        {
            ["Operation"] = "Search",
            ["ApiKey"] = "sensitive",
            ["Signature"] = "signature-value"
        });
        Assert.Equal("Search", result["Operation"]);
        Assert.Equal("***", result["ApiKey"]);
        Assert.Equal("***", result["Signature"]);
    }

    [Fact]
    public void RedactProperties_RecursesIntoNestedObjects()
    {
        var result = SensitiveDataRedactor.RedactProperties(new Dictionary<string, object?>
        {
            ["nested"] = new Dictionary<string, object?>
            {
                ["token"] = "nested-secret",
                ["url"] = "https://example.test?signature=abcdef&ok=1"
            }
        });

        var nested = Assert.IsAssignableFrom<IReadOnlyDictionary<string, object?>>(result["nested"]);
        Assert.Equal("***", nested["token"]);
        Assert.DoesNotContain("abcdef", Assert.IsType<string>(nested["url"]), StringComparison.Ordinal);
    }
}

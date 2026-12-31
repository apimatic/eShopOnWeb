using Microsoft.eShopWeb.Infrastructure.Maxio;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Maxio;

public class MaxioSettingsValidation
{
    [Theory]
    [InlineData("key", "acme", "family", null)]
    [InlineData("key", "acme", "family", "")]
    [InlineData("key", null, "family", "http://localhost:1234/maxio")]
    public void AcceptsCompleteSettings(string? apiKey, string? subdomain, string? family, string? baseUrl) =>
        Assert.True(Validate(apiKey, subdomain, family, baseUrl).Succeeded);

    [Theory]
    [InlineData(" ", "acme", "family", null, "Maxio:ApiKey")]
    [InlineData("key", null, "family", null, "Maxio:Subdomain")]
    [InlineData("key", "evil.example.com/", "family", null, "Maxio:Subdomain")]
    [InlineData("key", "acme", null, null, "Maxio:ProductFamilyHandle")]
    [InlineData("key", "acme", "family", "not a url", "Maxio:BaseUrl")]
    [InlineData("key", "acme", "family", "ftp://example.com", "Maxio:BaseUrl")]
    public void NamesTheOffendingKey(string? apiKey, string? subdomain, string? family, string? baseUrl, string key) =>
        Assert.Contains(key, Assert.Single(Validate(apiKey, subdomain, family, baseUrl).Failures!));

    private static Microsoft.Extensions.Options.ValidateOptionsResult Validate(string? apiKey, string? subdomain, string? family, string? baseUrl) =>
        new MaxioSettingsValidator().Validate(null, new MaxioSettings
        {
            ApiKey = apiKey,
            Subdomain = subdomain,
            ProductFamilyHandle = family,
            BaseUrl = baseUrl
        });
}

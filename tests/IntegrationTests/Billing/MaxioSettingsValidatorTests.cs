#nullable enable
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.Billing;

public class MaxioSettingsValidatorTests
{
    [Theory]
    [InlineData("key", "site", "family", null, null)]
    [InlineData("key", null, "family", "https://proxy.example.com", null)]
    [InlineData("key", "site", "family", "", null)]
    [InlineData(" ", "site", "family", null, "Maxio:ApiKey")]
    [InlineData("key", "site", null, null, "Maxio:ProductFamilyHandle")]
    [InlineData("key", null, "family", null, "Maxio:Subdomain")]
    [InlineData("key", "site.chargify.com", "family", null, "Maxio:Subdomain")]
    [InlineData("key", "site", "family", "proxy.example.com", "Maxio:BaseUrl")]
    public void NamesTheKeyThatIsWrong(string? apiKey, string? subdomain, string? family, string? baseUrl, string? expectedKey)
    {
        var result = new MaxioSettingsValidator().Validate(null, new MaxioSettings
        {
            ApiKey = apiKey,
            Subdomain = subdomain,
            ProductFamilyHandle = family,
            BaseUrl = baseUrl
        });

        Assert.Equal(expectedKey != null, result.Failed);
        if (expectedKey != null)
        {
            Assert.Contains(expectedKey, result.FailureMessage);
        }
    }
}

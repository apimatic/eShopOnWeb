#nullable enable
using Microsoft.eShopWeb.Infrastructure.Billing;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.Billing;

public class MaxioSettingsValidatorTests
{
    [Theory]
    [InlineData("key", "site", "family", null, null)]
    [InlineData("key", null, "family", "https://billing.example.com/api", null)]
    [InlineData(" ", "site", "family", null, "Maxio:ApiKey")]
    [InlineData("key", null, "family", " ", "Maxio:Subdomain")]
    [InlineData("key", "https://site.example.com", "family", null, "Maxio:Subdomain")]
    [InlineData("key", "site", null, null, "Maxio:ProductFamilyHandle")]
    [InlineData("key", "site", "family", "billing.example.com", "Maxio:BaseUrl")]
    public void NamesTheUnusableKey(string? apiKey, string? subdomain, string? family, string? baseUrl, string? faultyKey)
    {
        var result = new MaxioSettingsValidator().Validate(null, new MaxioSettings
        {
            ApiKey = apiKey,
            Subdomain = subdomain,
            ProductFamilyHandle = family,
            BaseUrl = baseUrl
        });

        Assert.Equal(faultyKey is null, result.Succeeded);
        if (faultyKey is not null)
        {
            Assert.Contains(faultyKey, result.FailureMessage);
        }
    }
}

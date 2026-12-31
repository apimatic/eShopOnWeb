#nullable enable
using MaxioAdvancedBilling;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.Billing;

public class MaxioSettingsTests
{
    [Theory]
    [InlineData("key", "site", "family", null, null)]
    [InlineData("key", null, "family", "https://proxy.example.com/maxio", null)]
    [InlineData(" ", "site", "family", null, "Maxio:ApiKey")]
    [InlineData("key", "", "family", "", "Maxio:Subdomain")]
    [InlineData("key", "https://site.chargify.com", "family", null, "Maxio:Subdomain")]
    [InlineData("key", "site", null, null, "Maxio:ProductFamilyHandle")]
    [InlineData("key", "site", "family", "proxy.example.com", "Maxio:BaseUrl")]
    public void NamesTheOffendingKey(string? apiKey, string? subdomain, string? family, string? baseUrl, string? offendingKey)
    {
        var result = new MaxioSettingsValidator().Validate(null, new MaxioSettings
        {
            ApiKey = apiKey, Subdomain = subdomain, ProductFamilyHandle = family, BaseUrl = baseUrl
        });

        Assert.Equal(offendingKey is null, result.Succeeded);
        if (offendingKey is not null)
        {
            Assert.Contains(offendingKey, result.FailureMessage);
        }
    }

    [Fact]
    public void UsesTheSubdomainUnlessABaseUrlIsGiven()
    {
        var derived = new MaxioAdvancedBillingClientOptions();
        BillingServiceCollectionExtensions.ConfigureClient(derived, new MaxioSettings { ApiKey = "key", Subdomain = "acme" });
        var overridden = new MaxioAdvancedBillingClientOptions();
        BillingServiceCollectionExtensions.ConfigureClient(overridden, new MaxioSettings { ApiKey = "key", Subdomain = "acme", BaseUrl = "http://localhost:1/x" });

        Assert.Equal("acme", derived.Server.Production.Us.Site);
        Assert.Equal(new MaxioAdvancedBillingClientOptions().Server.Production.Us.BaseUrl, derived.Server.Production.Us.BaseUrl);
        Assert.Equal("http://localhost:1/x", overridden.Server.Production.Us.BaseUrl);
        Assert.False(derived.Logging.LogRequestBody);
    }
}

using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure;

public class MaxioSettingsTests
{
    [Theory]
    [InlineData("acme", null, "https://acme.chargify.com/")]
    [InlineData("acme", "https://proxy.test", "https://proxy.test/")]
    [InlineData(null, "http://localhost:9000/api/v1/billing", "http://localhost:9000/api/v1/billing/")]
    [InlineData(null, "http://localhost:9000/api/v1/billing/", "http://localhost:9000/api/v1/billing/")]
    public void PrefersBaseUrlOverSubdomain(string? subdomain, string? baseUrl, string expected)
    {
        var settings = new MaxioSettings { ApiKey = "key", ProductFamilyHandle = "family", Subdomain = subdomain, BaseUrl = baseUrl };

        Assert.Null(settings.GetValidationError());
        Assert.Equal(expected, settings.GetBaseAddress().ToString());
    }

    [Theory]
    [InlineData(null, "family", "acme", null)]
    [InlineData("key", null, "acme", null)]
    [InlineData("key", "family", null, null)]
    [InlineData("key", "family", "evil.test/", null)]
    [InlineData("key", "family", "acme", "not-a-url")]
    public void ReportsInvalidSettings(string? apiKey, string? family, string? subdomain, string? baseUrl)
    {
        var settings = new MaxioSettings { ApiKey = apiKey, ProductFamilyHandle = family, Subdomain = subdomain, BaseUrl = baseUrl };

        Assert.NotNull(settings.GetValidationError());
    }
}

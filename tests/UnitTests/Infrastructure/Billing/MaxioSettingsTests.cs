using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

public class MaxioSettingsTests
{
    [Theory]
    [InlineData("acme", null, "https://acme.chargify.com/")]
    [InlineData("acme", "", "https://acme.chargify.com/")]
    [InlineData("acme", "https://acme.ebilling.maxio.com", "https://acme.ebilling.maxio.com/")]
    [InlineData(null, "http://localhost:1234/maxio/v1", "http://localhost:1234/maxio/v1/")]
    public void DeterminesApiBaseAddress(string? subdomain, string? baseUrl, string expected)
    {
        var settings = new MaxioSettings { Subdomain = subdomain, BaseUrl = baseUrl };

        Assert.Equal(expected, settings.GetApiBaseAddress().AbsoluteUri);
    }

    [Theory]
    [InlineData(null, "acme", "plans", null)]
    [InlineData("key", null, "plans", null)]
    [InlineData("key", "acme", " ", null)]
    [InlineData("key", "acme", "plans", "not a url")]
    [InlineData("key", "acme", "plans", "ftp://acme")]
    public void RejectsIncompleteOrMalformedSettings(string? apiKey, string? subdomain, string? family, string? baseUrl)
    {
        var settings = new MaxioSettings { ApiKey = apiKey, Subdomain = subdomain, ProductFamilyHandle = family, BaseUrl = baseUrl };

        Assert.Throws<BillingConfigurationException>(settings.Validate);
    }
}

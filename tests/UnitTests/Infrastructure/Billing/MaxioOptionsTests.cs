using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

public class MaxioOptionsTests
{
    [Fact]
    public void DerivesTheBaseAddressFromTheSubdomain()
    {
        var options = new MaxioOptions { Subdomain = "acme", BaseUrl = "" };

        Assert.Equal("https://acme.chargify.com/", options.ResolveBaseAddress().ToString());
    }

    [Theory]
    [InlineData("https://billing.example.test")]
    [InlineData("https://billing.example.test/")]
    public void PrefersTheBaseUrlOverride(string baseUrl)
    {
        var options = new MaxioOptions { Subdomain = "acme", BaseUrl = baseUrl };

        Assert.Equal("https://billing.example.test/", options.ResolveBaseAddress().ToString());
    }

    [Fact]
    public void KeepsAPathInTheBaseUrl()
    {
        var options = new MaxioOptions { BaseUrl = "http://localhost:9000/maxio" };

        Assert.Equal("http://localhost:9000/maxio/customers.json",
            new Uri(options.ResolveBaseAddress(), "customers.json").ToString());
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("evil.example/", null)]
    [InlineData("acme", "not a url")]
    public void RejectsUnusableSettings(string? subdomain, string? baseUrl)
    {
        var options = new MaxioOptions { Subdomain = subdomain, BaseUrl = baseUrl };

        Assert.Throws<BillingConfigurationException>(() => options.ResolveBaseAddress());
    }
}

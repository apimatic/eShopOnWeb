using Microsoft.eShopWeb.Infrastructure.Billing;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

public class MaxioOptionsTests
{
    [Fact]
    public void ResolveBaseUrl_UsesBaseUrlOverrideVerbatim()
    {
        var options = new MaxioOptions
        {
            Subdomain = "ignored-site",
            BaseUrl = "https://billing.example.com/api"
        };

        var uri = options.ResolveBaseUrl();

        Assert.Equal("https://billing.example.com/api", uri.ToString());
    }

    [Fact]
    public void ResolveBaseUrl_DerivesChargifyComDomainForUsEnvironment()
    {
        var options = new MaxioOptions { Subdomain = "acme" };

        var uri = options.ResolveBaseUrl();

        Assert.Equal("https://acme.chargify.com/", uri.ToString());
    }

    [Fact]
    public void ResolveBaseUrl_DefaultEnvironmentIsUs()
    {
        var options = new MaxioOptions { Subdomain = "acme", Environment = "" };

        Assert.Equal("US", new MaxioOptions().Environment);
        Assert.Equal("https://acme.chargify.com/", options.ResolveBaseUrl().ToString());
    }

    [Fact]
    public void ResolveBaseUrl_DerivesChargifyEuDomainForEuEnvironment()
    {
        var options = new MaxioOptions { Subdomain = "acme", Environment = "eu" };

        var uri = options.ResolveBaseUrl();

        Assert.Equal("https://acme.chargify.eu/", uri.ToString());
    }

    [Fact]
    public void ResolveBaseUrl_ThrowsWhenNeitherBaseUrlNorSubdomainIsConfigured()
    {
        var options = new MaxioOptions();

        var exception = Assert.Throws<BillingConfigurationException>(() => options.ResolveBaseUrl());

        Assert.Contains("Maxio:BaseUrl", exception.Message);
        Assert.Contains("Maxio:Subdomain", exception.Message);
    }

    [Fact]
    public void ResolveBaseUrl_ThrowsOnInvalidBaseUrl()
    {
        var options = new MaxioOptions { BaseUrl = "not-a-uri" };

        Assert.Throws<BillingConfigurationException>(() => options.ResolveBaseUrl());
    }

    [Fact]
    public void PaymentCollectionMethod_DefaultsToRemittance()
    {
        Assert.Equal("remittance", new MaxioOptions().PaymentCollectionMethod);
    }
}
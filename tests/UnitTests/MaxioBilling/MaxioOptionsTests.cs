using System;
using Microsoft.eShopWeb.MaxioBilling;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.MaxioBilling;

public class MaxioOptionsTests
{
    [Fact]
    public void ResolveBaseUri_UsesBaseUrlOverrideVerbatim()
    {
        var options = new MaxioOptions
        {
            ApiKey = "key",
            Subdomain = "ignored",
            BaseUrl = "https://billing.example.com/api",
        };

        Assert.Equal("https://billing.example.com/api/", options.ResolveBaseUri().AbsoluteUri);
    }

    [Fact]
    public void ResolveBaseUri_PreservesBaseUrlTrailingSlash()
    {
        var options = new MaxioOptions { BaseUrl = "https://billing.example.com/" };

        Assert.Equal("https://billing.example.com/", options.ResolveBaseUri().AbsoluteUri);
    }

    [Fact]
    public void ResolveBaseUri_ThrowsForNonHttpBaseUrl()
    {
        var options = new MaxioOptions { BaseUrl = "ftp://billing.example.com" };

        Assert.Throws<MaxioConfigurationException>(() => options.ResolveBaseUri());
    }

    [Fact]
    public void ResolveBaseUri_DerivesUsHostFromSubdomain()
    {
        var options = new MaxioOptions { Subdomain = "test-site", Environment = "US" };

        Assert.Equal("https://test-site.chargify.com/", options.ResolveBaseUri().AbsoluteUri);
    }

    [Fact]
    public void ResolveBaseUri_DefaultsToUsEnvironment()
    {
        var options = new MaxioOptions { Subdomain = "test-site" };

        Assert.Equal("https://test-site.chargify.com/", options.ResolveBaseUri().AbsoluteUri);
    }

    [Fact]
    public void ResolveBaseUri_DerivesEuHostFromSubdomain()
    {
        var options = new MaxioOptions { Subdomain = "test-site", Environment = "EU" };

        Assert.Equal("https://test-site.ebilling.maxio.com/", options.ResolveBaseUri().AbsoluteUri);
    }

    [Fact]
    public void ResolveBaseUri_ThrowsWhenNeitherSubdomainNorBaseUrlSet()
    {
        var options = new MaxioOptions { ApiKey = "key" };

        Assert.Throws<MaxioConfigurationException>(() => options.ResolveBaseUri());
    }

    [Fact]
    public void Validate_ThrowsWhenApiKeyMissing()
    {
        var options = new MaxioOptions { Subdomain = "test-site", ProductFamilyHandle = "family" };

        var exception = Assert.Throws<MaxioConfigurationException>(() => options.Validate());
        Assert.Contains("ApiKey", exception.Message);
    }

    [Fact]
    public void Validate_ThrowsWhenProductFamilyHandleMissing()
    {
        var options = new MaxioOptions { ApiKey = "key", Subdomain = "test-site" };

        var exception = Assert.Throws<MaxioConfigurationException>(() => options.Validate());
        Assert.Contains("ProductFamilyHandle", exception.Message);
    }

    [Fact]
    public void Validate_SucceedsWhenFullyConfigured()
    {
        var options = new MaxioOptions
        {
            ApiKey = "key",
            Subdomain = "test-site",
            ProductFamilyHandle = "test-family",
        };

        options.Validate();
    }

    [Fact]
    public void PaymentCollectionMethod_DefaultsToRemittance()
    {
        Assert.Equal("remittance", new MaxioOptions().PaymentCollectionMethod);
    }
}
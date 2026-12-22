using Microsoft.eShopWeb.PublicApi.Maxio;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.PublicApi.Maxio;

public class MaxioOptionsTests
{
    [Fact]
    public void DerivesUsBaseUrlFromSubdomain()
    {
        var options = new MaxioOptions { Subdomain = "acme" };

        Assert.Equal("https://acme.chargify.com", options.ResolveBaseUrl());
    }

    [Fact]
    public void DerivesEuBaseUrlFromSubdomainWhenEnvironmentIsEu()
    {
        var options = new MaxioOptions { Subdomain = "acme", Environment = "EU" };

        Assert.Equal("https://acme.ebilling.maxio.com", options.ResolveBaseUrl());
    }

    [Fact]
    public void DefaultsToUsEnvironment()
    {
        var options = new MaxioOptions { Subdomain = "acme", Environment = "" };

        Assert.Equal("https://acme.chargify.com", options.ResolveBaseUrl());
    }

    [Fact]
    public void BaseUrlOverrideWinsAndIsTrimmed()
    {
        var options = new MaxioOptions
        {
            Subdomain = "acme",
            BaseUrl = "https://billing.example.com/api/"
        };

        Assert.Equal("https://billing.example.com/api", options.ResolveBaseUrl());
    }

    [Fact]
    public void ThrowsWhenSubdomainMissing()
    {
        var options = new MaxioOptions();

        Assert.Throws<MaxioConfigurationException>(() => options.ResolveBaseUrl());
    }

    [Fact]
    public void RequireApiKeyThrowsWhenMissing()
    {
        var options = new MaxioOptions();

        Assert.Throws<MaxioConfigurationException>(() => options.RequireApiKey());
    }

    [Fact]
    public void RequireApiKeyReturnsConfiguredKey()
    {
        var options = new MaxioOptions { ApiKey = "key-123" };

        Assert.Equal("key-123", options.RequireApiKey());
    }
}
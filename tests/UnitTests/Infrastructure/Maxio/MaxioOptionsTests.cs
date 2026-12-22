using System;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Maxio;

public class MaxioOptionsTests
{
    [Fact]
    public void ResolveBaseAddress_UsesBaseUrlVerbatimWhenSet()
    {
        var options = new MaxioOptions
        {
            ApiKey = "key",
            Subdomain = "ignored-site",
            BaseUrl = "https://billing.example.com/api-root"
        };

        Assert.Equal(new Uri("https://billing.example.com/api-root"), options.ResolveBaseAddress());
    }

    [Fact]
    public void ResolveBaseAddress_DerivesFromSubdomainWhenNoOverride()
    {
        var options = new MaxioOptions
        {
            ApiKey = "key",
            Subdomain = "demo-site"
        };

        // Spec server template: https://{site}.chargify.com
        Assert.Equal(new Uri("https://demo-site.chargify.com"), options.ResolveBaseAddress());
    }

    [Fact]
    public void ResolveBaseAddress_Throws_WhenApiKeyMissing()
    {
        var options = new MaxioOptions { Subdomain = "site" };

        Assert.Throws<MaxioNotConfiguredException>(() => options.ResolveBaseAddress());
    }

    [Fact]
    public void ResolveBaseAddress_Throws_WhenNoBaseUrlOrSubdomain()
    {
        var options = new MaxioOptions { ApiKey = "key" };

        Assert.Throws<MaxioNotConfiguredException>(() => options.ResolveBaseAddress());
    }

    [Fact]
    public void ResolveBaseAddress_Throws_WhenBaseUrlIsNotAbsoluteHttp()
    {
        var options = new MaxioOptions
        {
            ApiKey = "key",
            BaseUrl = "not-a-url"
        };

        Assert.Throws<InvalidOperationException>(() => options.ResolveBaseAddress());
    }

    [Fact]
    public void IsConfigured_ReflectsRequiredKeys()
    {
        Assert.False(new MaxioOptions().IsConfigured);
        Assert.False(new MaxioOptions { ApiKey = "key" }.IsConfigured);
        Assert.False(new MaxioOptions { Subdomain = "site" }.IsConfigured);
        Assert.True(new MaxioOptions { ApiKey = "key", Subdomain = "site" }.IsConfigured);
        Assert.True(new MaxioOptions { ApiKey = "key", BaseUrl = "https://x.example.com" }.IsConfigured);
    }
}
using System;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Billing;

public class MaxioOptionsTests
{
    [Fact]
    public void DerivesUsBaseUrlFromSubdomainWhenBaseUrlIsNotSet()
    {
        var options = new MaxioOptions
        {
            Subdomain = "cp-exp-3"
        };

        var uri = options.ResolveBaseUri();

        Assert.Equal("https://cp-exp-3.chargify.com/", uri.ToString());
    }

    [Fact]
    public void UsesConfiguredBaseUrlVerbatimWhenSet()
    {
        var options = new MaxioOptions
        {
            Subdomain = "cp-exp-3",
            BaseUrl = "https://billing-proxy.example.test/maxio"
        };

        var uri = options.ResolveBaseUri();

        Assert.Equal("https://billing-proxy.example.test/maxio/", uri.ToString());
    }

    [Fact]
    public void ThrowsWhenNeitherBaseUrlNorSubdomainIsConfigured()
    {
        var options = new MaxioOptions();

        Assert.Throws<MaxioConfigurationException>(() => options.ResolveBaseUri());
    }

    [Fact]
    public void ThrowsWhenBaseUrlIsNotAbsolute()
    {
        var options = new MaxioOptions
        {
            BaseUrl = "not-a-url"
        };

        Assert.Throws<MaxioConfigurationException>(() => options.ResolveBaseUri());
    }
}

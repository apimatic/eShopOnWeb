using Microsoft.eShopWeb.Infrastructure;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure;

public class MaxioOptionsTests
{
    [Fact]
    public void DerivesApiBaseUrlFromSubdomain()
    {
        var options = new MaxioOptions { Subdomain = "Example-Site" };

        Assert.Equal("https://example-site.chargify.com/", options.ResolveBaseUrl().AbsoluteUri);
    }

    [Fact]
    public void UsesBaseUrlVerbatimWhenConfigured()
    {
        var options = new MaxioOptions
        {
            Subdomain = "ignored",
            BaseUrl = "https://maxio-proxy.internal.test/apiv1/"
        };

        Assert.Equal("https://maxio-proxy.internal.test/apiv1/", options.ResolveBaseUrl().AbsoluteUri);
    }

    [Fact]
    public void RejectsMissingSubdomainAndBaseUrl()
    {
        Assert.Throws<InvalidOperationException>(() => new MaxioOptions().ResolveBaseUrl());
    }
}

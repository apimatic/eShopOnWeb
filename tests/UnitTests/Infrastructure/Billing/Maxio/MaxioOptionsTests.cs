using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing.Maxio;

public class MaxioOptionsTests
{
    [Fact]
    public void GetApiBaseUrl_DerivesBaseUrlFromSubdomain()
    {
        var options = new MaxioOptions { Subdomain = "my-site" };

        Assert.Equal("https://my-site.chargify.com", options.GetApiBaseUrl());
    }

    [Fact]
    public void GetApiBaseUrl_UsesBaseUrlOverrideVerbatim()
    {
        var options = new MaxioOptions
        {
            Subdomain = "ignored",
            BaseUrl = "http://localhost:9000/custom-prefix/"
        };

        Assert.Equal("http://localhost:9000/custom-prefix/", options.GetApiBaseUrl());
    }

    [Fact]
    public void GetApiKey_ThrowsWhenMissing()
    {
        var options = new MaxioOptions();

        Assert.Throws<MaxioConfigurationException>(() => options.GetApiKey());
    }
}

using Microsoft.eShopWeb.Infrastructure.Configuration;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Subscriptions;

public class MaxioSettingsTests
{
    [Fact]
    public void GetBaseUrl_DerivesFromSubdomain()
    {
        var settings = new MaxioSettings { Subdomain = "sandbox-site" };

        Assert.Equal("https://sandbox-site.chargify.com/", settings.GetBaseUrl());
    }

    [Fact]
    public void GetBaseUrl_UsesConfiguredOverrideVerbatim()
    {
        var settings = new MaxioSettings
        {
            Subdomain = "should-be-ignored",
            BaseUrl = "https://proxy.example.test/custom-root/"
        };

        Assert.Equal("https://proxy.example.test/custom-root/", settings.GetBaseUrl());
    }
}

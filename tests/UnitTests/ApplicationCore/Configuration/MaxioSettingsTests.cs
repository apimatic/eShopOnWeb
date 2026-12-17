using System;
using Microsoft.eShopWeb.ApplicationCore.Configuration;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Configuration;

public class MaxioSettingsTests
{
    [Fact]
    public void DerivesBaseUriFromSubdomain()
    {
        var settings = new MaxioSettings
        {
            ApiKey = "test-key",
            Subdomain = "test-site"
        };

        Assert.Equal("https://test-site.chargify.com/", settings.GetApiBaseUri().ToString());
    }

    [Fact]
    public void UsesBaseUrlOverrideVerbatim()
    {
        var settings = new MaxioSettings
        {
            ApiKey = "test-key",
            Subdomain = "test-site",
            BaseUrl = "https://billing.example.test/custom-base"
        };

        Assert.Equal("https://billing.example.test/custom-base/", settings.GetApiBaseUri().ToString());
    }

    [Fact]
    public void RequiresApiKey()
    {
        var settings = new MaxioSettings
        {
            Subdomain = "test-site"
        };

        Assert.Throws<InvalidOperationException>(() => settings.GetApiBaseUri());
    }

    [Fact]
    public void RequiresSubdomainWhenBaseUrlIsNotSet()
    {
        var settings = new MaxioSettings
        {
            ApiKey = "test-key"
        };

        Assert.Throws<InvalidOperationException>(() => settings.GetApiBaseUri());
    }
}

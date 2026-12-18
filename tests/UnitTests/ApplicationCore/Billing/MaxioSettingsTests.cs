using System;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Billing;

public class MaxioSettingsTests
{
    [Fact]
    public void ResolveBaseUrl_DerivesUsHostFromSubdomain()
    {
        var settings = new MaxioSettings { Subdomain = "example-site" };

        Assert.Equal("https://example-site.chargify.com", settings.ResolveBaseUrl("US"));
        Assert.Equal("https://example-site.chargify.com", settings.ResolveBaseUrl(null));
    }

    [Fact]
    public void ResolveBaseUrl_DerivesEuHostFromSubdomain()
    {
        var settings = new MaxioSettings { Subdomain = "example-site" };

        Assert.Equal("https://example-site.ebilling.maxio.com", settings.ResolveBaseUrl("EU"));
    }

    [Fact]
    public void ResolveBaseUrl_UsesBaseUrlOverrideVerbatim()
    {
        var settings = new MaxioSettings
        {
            Subdomain = "ignored",
            BaseUrl = "https://billing.example.test/api/v1/billing/"
        };

        Assert.Equal("https://billing.example.test/api/v1/billing", settings.ResolveBaseUrl("EU"));
    }

    [Fact]
    public void Validate_RequiresApiKeyAndProductFamily()
    {
        var settings = new MaxioSettings();
        Assert.Throws<InvalidOperationException>(() => settings.Validate());

        settings.ApiKey = "key";
        settings.BaseUrl = "https://billing.example.test";
        Assert.Throws<InvalidOperationException>(() => settings.Validate());

        settings.ProductFamilyHandle = "family";
        settings.Validate();
    }
}

using Microsoft.eShopWeb.PublicApi.SubscriptionBilling;
using Xunit;

namespace Microsoft.eShopWeb.FunctionalTests.SubscriptionBilling;

public class MaxioSettingsTests
{
    [Fact]
    public void BuildBaseUrl_UsesUsHostByDefault()
    {
        var settings = new MaxioSettings { Subdomain = "test-site" };

        Assert.Equal("https://test-site.chargify.com", MaxioSettings.BuildBaseUrl(settings, "US"));
        Assert.Equal("https://test-site.chargify.com", MaxioSettings.BuildBaseUrl(settings, null));
    }

    [Fact]
    public void BuildBaseUrl_UsesEuHostForEuEnvironment()
    {
        var settings = new MaxioSettings { Subdomain = "test-site" };

        Assert.Equal("https://test-site.ebilling.maxio.com", MaxioSettings.BuildBaseUrl(settings, "eu"));
    }

    [Fact]
    public void BuildBaseUrl_UsesExplicitOverrideVerbatim()
    {
        var settings = new MaxioSettings
        {
            Subdomain = "ignored",
            BaseUrl = "https://maxio-proxy.example.test/api"
        };

        Assert.Equal("https://maxio-proxy.example.test/api", MaxioSettings.BuildBaseUrl(settings, "US"));
    }

    [Fact]
    public void GetMissingSettings_ReportsRequiredKeys()
    {
        var settings = new MaxioSettings { ApiKey = "present", ProductFamilyHandle = "plans" };

        Assert.Equal(new[] { "Maxio:Subdomain" }, settings.GetMissingSettings());
        Assert.False(settings.IsConfigured);
    }
}

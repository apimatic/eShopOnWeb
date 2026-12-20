using Microsoft.eShopWeb.PublicApi.Subscriptions.Configuration;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Subscriptions;

public class MaxioSettingsTests
{
    [Fact]
    public void BaseUrlIsDerivedFromSubdomainWhenNoOverrideIsSet()
    {
        var settings = new MaxioSettings
        {
            ApiKey = "test-key",
            Subdomain = "test-site",
            ProductFamilyHandle = "test-family"
        };

        Assert.True(settings.IsValid());
        Assert.Equal("https://test-site.chargify.com", settings.ApiBaseUrl);
    }

    [Fact]
    public void BaseUrlOverrideIsUsedInsteadOfSubdomain()
    {
        var settings = new MaxioSettings
        {
            ApiKey = "test-key",
            Subdomain = "ignored",
            ProductFamilyHandle = "test-family",
            BaseUrl = "https://maxio.example.test/sandbox/"
        };

        Assert.True(settings.IsValid());
        Assert.Equal("https://maxio.example.test/sandbox/", settings.ApiBaseUrl);
    }
}

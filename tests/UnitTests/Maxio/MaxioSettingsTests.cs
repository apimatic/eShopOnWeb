using System;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Maxio;

public class MaxioSettingsTests
{
    [Fact]
    public void ValidateOrThrow_CompleteSettings_Passes()
    {
        MaxioSettings.ValidateOrThrow(MaxioTestHelpers.Settings());
    }

    [Fact]
    public void ValidateOrThrow_MissingApiKey_ThrowsNamingTheKey_NeverEchoingAValue()
    {
        var settings = MaxioTestHelpers.Settings();
        settings.ApiKey = "   ";
        settings.Subdomain = "sentinel-site";

        var ex = Assert.Throws<InvalidOperationException>(() => MaxioSettings.ValidateOrThrow(settings));

        Assert.Contains("Maxio:ApiKey", ex.Message);
        Assert.DoesNotContain("sentinel-site", ex.Message); // a value from another key must not leak into the message
    }

    [Fact]
    public void ValidateOrThrow_MissingSubdomain_ThrowsNamingTheKey()
    {
        var settings = MaxioTestHelpers.Settings();
        settings.Subdomain = null;

        var ex = Assert.Throws<InvalidOperationException>(() => MaxioSettings.ValidateOrThrow(settings));

        Assert.Contains("Maxio:Subdomain", ex.Message);
    }

    [Fact]
    public void ValidateOrThrow_MissingProductFamilyHandle_ThrowsNamingTheKey()
    {
        var settings = MaxioTestHelpers.Settings();
        settings.ProductFamilyHandle = string.Empty;

        var ex = Assert.Throws<InvalidOperationException>(() => MaxioSettings.ValidateOrThrow(settings));

        Assert.Contains("Maxio:ProductFamilyHandle", ex.Message);
    }
}
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

public class MaxioSettingsValidatorTests
{
    [Theory]
    [InlineData("my-site", null, true)]
    [InlineData(null, "http://localhost:1234/api", true)]
    [InlineData("ignored/when overridden", "https://my-site.ebilling.maxio.com", true)]
    [InlineData(null, null, false)]
    [InlineData("evil.example/?", null, false)]
    [InlineData("my-site\n", null, false)]
    [InlineData("my-site", "not a url", false)]
    [InlineData("my-site", "ftp://my-site", false)]
    public void ValidatesAddress(string? subdomain, string? baseUrl, bool valid)
    {
        var settings = new MaxioSettings { ApiKey = "key", ProductFamilyHandle = "family", Subdomain = subdomain, BaseUrl = baseUrl };

        Assert.Equal(valid, new MaxioSettingsValidator().Validate(null, settings).Succeeded);
    }

    [Fact]
    public void ReportsEverythingMissingAtOnce()
    {
        var result = new MaxioSettingsValidator().Validate(null, new MaxioSettings());

        Assert.Equal(3, result.Failures!.Count());
    }
}

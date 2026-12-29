using Microsoft.eShopWeb.PublicApi.Maxio;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.PublicApi;

public class MaxioSettingsTests
{
    private static MaxioSettings Valid() => new() { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "f" };

    [Fact]
    public void ValidSettingsPass() => Assert.Null(MaxioSettings.Validate(Valid()));

    [Theory]
    [InlineData("ApiKey")]
    [InlineData("Subdomain")]
    [InlineData("ProductFamilyHandle")]
    public void BlankRequiredKeyIsReportedByName(string key)
    {
        var s = Valid();
        typeof(MaxioSettings).GetProperty(key)!.SetValue(s, "  ");
        var message = MaxioSettings.Validate(s);
        Assert.NotNull(message);
        Assert.Contains("Maxio:" + key, message);
    }

    [Fact]
    public void BaseUrlMustBeAbsoluteHttp()
    {
        var s = Valid();
        s.BaseUrl = "not a url";
        Assert.NotNull(MaxioSettings.Validate(s));
        s.BaseUrl = "http://localhost:1234";
        Assert.Null(MaxioSettings.Validate(s));
    }
}

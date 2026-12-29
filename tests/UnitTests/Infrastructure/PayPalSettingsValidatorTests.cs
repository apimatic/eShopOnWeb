using Microsoft.eShopWeb.Infrastructure.Payments;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure;

public class PayPalSettingsValidatorTests
{
    private static PayPalSettings Valid() => new()
    {
        ClientId = "id", ClientSecret = "secret", Environment = "sandbox", Currency = "USD"
    };

    private static bool Ok(PayPalSettings s) => new PayPalSettingsValidator().Validate(null, s).Succeeded;

    [Fact]
    public void AcceptsCompleteSandboxSettings() => Assert.True(Ok(Valid()));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void RejectsMissingOrBlankCredentialParts(string? blank)
    {
        var noId = Valid(); noId.ClientId = blank;
        var noSecret = Valid(); noSecret.ClientSecret = blank;
        Assert.False(Ok(noId));
        Assert.False(Ok(noSecret));
    }

    [Theory]
    [InlineData("US")]
    [InlineData("JPY")]
    [InlineData("")]
    public void RejectsUnusableCurrency(string currency)
    {
        var s = Valid(); s.Currency = currency;
        Assert.False(Ok(s));
    }

    [Fact]
    public void NonSandboxEnvironmentNeedsAnExplicitBaseUrl()
    {
        var s = Valid(); s.Environment = "live";
        Assert.False(Ok(s));
        s.BaseUrl = "https://api-m.paypal.example";
        Assert.True(Ok(s));
    }

    [Fact]
    public void RejectsMalformedBaseUrl()
    {
        var s = Valid(); s.BaseUrl = "not a url";
        Assert.False(Ok(s));
    }
}

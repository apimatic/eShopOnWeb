using System;
using Microsoft.eShopWeb.Infrastructure.Payments;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Payments;

public class PayPalSettingsTests
{
    private static PayPalSettings Valid() => new()
    {
        ClientId = "id", ClientSecret = "secret", Environment = "sandbox", Currency = "USD"
    };

    [Fact]
    public void Valid_settings_pass() => Valid().Validate();

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Blank_client_id_or_secret_refuses_to_start(string? blank)
    {
        var s = Valid(); s.ClientId = blank;
        Assert.Contains("PayPal:ClientId", Assert.Throws<InvalidOperationException>(s.Validate).Message);
        s = Valid(); s.ClientSecret = blank;
        Assert.Contains("PayPal:ClientSecret", Assert.Throws<InvalidOperationException>(s.Validate).Message);
    }

    [Fact]
    public void Bad_currency_or_environment_refuses_to_start()
    {
        var s = Valid(); s.Currency = "US";
        Assert.Throws<InvalidOperationException>(s.Validate);
        s = Valid(); s.Environment = "live";
        Assert.Throws<InvalidOperationException>(s.Validate);
    }

    [Fact]
    public void Customer_id_is_derived_stable_and_fits_paypal_limits()
    {
        var a = SavedCardService.CustomerIdFor("Shopper@Example.com");
        Assert.Equal(a, SavedCardService.CustomerIdFor(" shopper@example.com "));
        Assert.NotEqual(a, SavedCardService.CustomerIdFor("other@example.com"));
        Assert.InRange(a.Length, 7, 22);
    }
}

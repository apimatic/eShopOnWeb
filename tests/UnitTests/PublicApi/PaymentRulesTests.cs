using Microsoft.eShopWeb.PublicApi.Payments;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.PublicApi;

public class PaymentRulesTests
{
    [Theory]
    [InlineData("USD", 29.0, "29.00")]
    [InlineData("USD", 8.505, "8.51")]
    [InlineData("JPY", 1200.4, "1200")]
    public void Amounts_are_formatted_to_the_currency_minor_unit(string currency, double amount, string expected)
    {
        var s = new PayPalSettings { Currency = currency };
        Assert.Equal(expected, s.Format((decimal)amount));
    }

    [Fact]
    public void Settings_require_every_credential_and_a_known_environment()
    {
        var ok = new PayPalSettings { ClientId = "a", ClientSecret = "b", Environment = "sandbox", Currency = "USD" };
        Assert.Null(ok.Validate());
        Assert.NotNull(new PayPalSettings { ClientId = "a", ClientSecret = " ", Environment = "sandbox", Currency = "USD" }.Validate());
        Assert.NotNull(new PayPalSettings { ClientId = "a", ClientSecret = "b", Environment = "live", Currency = "USD" }.Validate());
        Assert.Null(new PayPalSettings { ClientId = "a", ClientSecret = "b", Environment = "live", Currency = "USD", BaseUrl = "https://example.test" }.Validate());
    }

    [Theory]
    [InlineData("12/30", "2030-12")]
    [InlineData("1/2031", "2031-01")]
    [InlineData("2030-12", "2030-12")]
    public void Expiry_is_normalised(string input, string expected) => Assert.Equal(expected, CardParsing.NormalizeExpiry(input));

    [Fact]
    public void Invalid_card_input_is_rejected_without_echoing_it()
    {
        var ex = Assert.Throws<PaymentRuleException>(() => CardParsing.Parse("n", "4111", "12/30", "123"));
        Assert.DoesNotContain("4111", ex.Message);
    }
}

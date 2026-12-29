using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Payments;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Payments;

public class SmallUnitTests
{
    [Theory]
    [InlineData(47.5, "USD", "47.50")]
    [InlineData(0.1, "USD", "0.10")]
    [InlineData(10.005, "USD", "10.01")]
    [InlineData(1234, "JPY", "1234")]
    public void AmountsAreRenderedToTheCurrencyExponent(double value, string currency, string expected) =>
        Assert.Equal(expected, PayPalMoney.Format((decimal)value, currency));

    [Theory]
    [InlineData("2030-12", "2030-12")]
    [InlineData("12/30", "2030-12")]
    [InlineData("01/2031", "2031-01")]
    public void ExpiryIsNormalised(string input, string expected) => Assert.Equal(expected, CardValidator.NormalizeExpiry(input));

    [Fact]
    public void CardValidationRejectsBadNumbersWithoutEchoingThem()
    {
        var ex = Assert.Throws<PaymentException>(() => CardValidator.Validate(new CardInput("n", "4111111111111112", "2030-12", "123", null)));
        Assert.DoesNotContain("4111", ex.Message);
    }

    [Fact]
    public async Task KeyedLockSerialisesAndForgetsKeys()
    {
        var l = new KeyedLock();
        var a = await l.AcquireAsync("k");
        var waiter = l.AcquireAsync("k");
        Assert.False(waiter.IsCompleted);
        a.Dispose();
        (await waiter).Dispose();
        Assert.Equal(0, l.ActiveKeys);
    }

    [Theory]
    [InlineData(null, "id", "sandbox", "USD", null, false)]
    [InlineData("id", " ", "sandbox", "USD", null, false)]
    [InlineData("id", "secret", "sandbox", "USD", null, true)]
    [InlineData("id", "secret", "live", "USD", null, false)]
    [InlineData("id", "secret", "live", "USD", "https://stub.example", true)]
    [InlineData("id", "secret", "sandbox", "US", null, false)]
    public void StartupValidation(string? id, string? secret, string env, string cur, string? url, bool valid)
    {
        var r = new PayPalOptionsValidator().Validate(null, new PayPalOptions { ClientId = id, ClientSecret = secret, Environment = env, Currency = cur, BaseUrl = url });
        Assert.Equal(valid, r.Succeeded);
    }
}

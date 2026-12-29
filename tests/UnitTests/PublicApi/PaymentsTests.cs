using System;
using Microsoft.eShopWeb.PublicApi.Payments;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.PublicApi;

public class PayPalSettingsTests
{
    private static PayPalSettings Valid() => new() { ClientId = "id", ClientSecret = "secret", Environment = "sandbox", Currency = "USD" };

    [Fact]
    public void ValidSettingsPass() => Valid().Validate();

    [Theory]
    [InlineData("", "secret", "PayPal:ClientId")]
    [InlineData("id", " ", "PayPal:ClientSecret")]
    public void BlankCredentialFailsAndNamesTheKey(string id, string secret, string key)
    {
        var s = Valid(); s.ClientId = id; s.ClientSecret = secret;
        var ex = Assert.Throws<InvalidOperationException>(s.Validate);
        Assert.Contains(key, ex.Message);
    }

    [Fact]
    public void UnknownEnvironmentNeedsBaseUrl()
    {
        var s = Valid(); s.Environment = "live";
        Assert.Throws<InvalidOperationException>(s.Validate);
        s.BaseUrl = "https://example.test";
        s.Validate();
    }

    [Fact]
    public void ZeroDecimalCurrencyIsRefused()
    {
        var s = Valid(); s.Currency = "JPY";
        Assert.Throws<InvalidOperationException>(s.Validate);
    }
}

public class CardMapperTests
{
    [Theory]
    [InlineData("2030-12", "2030-12")]
    [InlineData("12/30", "2030-12")]
    [InlineData("1/2031", "2031-01")]
    public void ExpiryIsNormalized(string raw, string expected) => Assert.Equal(expected, CardMapper.NormalizeExpiry(raw));

    [Theory]
    [InlineData("2030-13")]
    [InlineData("abc")]
    [InlineData("")]
    public void BadExpiryIsRejected(string raw) => Assert.Throws<PaymentException>(() => CardMapper.NormalizeExpiry(raw));

    [Fact]
    public void ValidateRejectsShortNumberAndBadCvv()
    {
        Assert.Throws<PaymentException>(() => CardMapper.Validate(new CardInput { Number = "4111", Expiry = "2030-12", SecurityCode = "123" }));
        Assert.Throws<PaymentException>(() => CardMapper.Validate(new CardInput { Number = "4111111111111111", Expiry = "2030-12", SecurityCode = "1" }));
        var (n, e) = CardMapper.Validate(new CardInput { Number = "4111 1111 1111 1111", Expiry = "2030-12", SecurityCode = "123" });
        Assert.Equal("4111111111111111", n);
        Assert.Equal("2030-12", e);
    }

    [Fact]
    public void CardInputToStringNeverLeaksNumber() =>
        Assert.DoesNotContain("4111", new CardInput { Number = "4111111111111111" }.ToString());

    [Fact]
    public void FingerprintIsStableAndKeyed()
    {
        var a = CardMapper.Fingerprint("k1", "s", "4111111111111111", "2030-12");
        Assert.Equal(a, CardMapper.Fingerprint("k1", "s", "4111111111111111", "2030-12"));
        Assert.NotEqual(a, CardMapper.Fingerprint("k2", "s", "4111111111111111", "2030-12"));
        Assert.DoesNotContain("4111", a);
    }
}

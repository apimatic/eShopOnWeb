using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Microsoft.eShopWeb.PublicApi.Payments;

namespace PublicApiIntegrationTests;

[TestClass]
public class PayPalSettingsTests
{
    private static PayPalSettings Valid() => new() { ClientId = "a", ClientSecret = "b", Environment = "sandbox", Currency = "usd" };

    [TestMethod] public void Valid_settings_pass_and_currency_is_normalised() { var s = Valid(); s.Validate(); Assert.AreEqual("USD", s.Currency); }
    [TestMethod] public void Blank_secret_refuses_to_start() { var s = Valid(); s.ClientSecret = " "; Assert.ThrowsException<InvalidOperationException>(s.Validate); }
    [TestMethod] public void Unknown_environment_is_rejected() { var s = Valid(); s.Environment = "live"; Assert.ThrowsException<InvalidOperationException>(s.Validate); }
    [TestMethod] public void Money_is_two_decimals_invariant() => Assert.AreEqual("47.50", Valid().Money(47.5m));
    [TestMethod] public void Card_tostring_never_leaks() => Assert.IsFalse(new CardDetails { Number = "4111111111111111" }.ToString().Contains("4111"));
}

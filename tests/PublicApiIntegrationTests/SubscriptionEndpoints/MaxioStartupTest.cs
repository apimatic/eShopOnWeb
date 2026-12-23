using System;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>A missing Maxio setting must stop the host from starting — not surface on a shopper's first request.</summary>
[TestClass]
public class MaxioStartupTest
{
    [DataTestMethod]
    [DataRow("Maxio:ApiKey", "", "Maxio:ApiKey")]
    [DataRow("Maxio:ApiKey", "   ", "Maxio:ApiKey")]
    [DataRow("Maxio:ProductFamilyHandle", "", "Maxio:ProductFamilyHandle")]
    [DataRow("Maxio:BaseUrl", "", "Maxio:Subdomain")] // no base URL override and no subdomain to derive one from
    [DataRow("Maxio:BaseUrl", "not-a-url", "Maxio:BaseUrl")]
    public void TheHostRefusesToStartWithoutAUsableMaxioConfiguration(string key, string value, string namedInError)
    {
        using var factory = new SubscriptionApiFactory();
        factory.MaxioSettings[key] = value;

        var ex = Assert.ThrowsException<OptionsValidationException>(() => factory.CreateShopperClient());

        StringAssert.Contains(ex.Message, namedInError, "the message names the key to set");
        Assert.IsFalse(ex.Message.Contains(SubscriptionApiFactory.TestApiKey, StringComparison.Ordinal), "and never echoes a value");
    }

    [TestMethod]
    public void TheSubdomainIsNotRequiredWhenABaseUrlIsSet()
    {
        using var factory = new SubscriptionApiFactory();
        factory.MaxioSettings["Maxio:Subdomain"] = "";

        using var client = factory.CreateShopperClient(); // starts
    }
}

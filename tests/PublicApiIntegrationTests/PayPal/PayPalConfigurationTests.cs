using System.Linq;
using Microsoft.eShopWeb.PublicApi.PayPal;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.PayPal;

[TestClass]
public class PayPalConfigurationTests
{
    private static PayPalOptions Valid() => new() { ClientId = "a", ClientSecret = "b", Environment = "sandbox", Currency = "USD" };

    [TestMethod]
    public void ValidOptionsHaveNoProblems() => Assert.AreEqual(0, Valid().Validate().Count);

    [TestMethod]
    public void EveryMissingPartIsNamedByKeyAndNeverByValue()
    {
        var problems = new PayPalOptions { ClientSecret = "super-secret-value" }.Validate();
        Assert.IsTrue(problems.Any(p => p.Contains("PayPal:ClientId")));
        Assert.IsTrue(problems.Any(p => p.Contains("PayPal:Environment")));
        Assert.IsTrue(problems.Any(p => p.Contains("PayPal:Currency")));
        Assert.IsFalse(problems.Any(p => p.Contains("super-secret-value")));
    }

    [TestMethod]
    public void BlankSecretIsRejected()
    {
        var o = Valid();
        o.ClientSecret = "  ";
        Assert.IsTrue(o.Validate().Any(p => p.Contains("PayPal:ClientSecret")));
    }

    [TestMethod]
    [DataRow("production")]
    [DataRow("live")]
    public void OnlySandboxIsAccepted(string env)
    {
        var o = Valid();
        o.Environment = env;
        Assert.IsTrue(o.Validate().Any(p => p.Contains("PayPal:Environment")));
    }

    [TestMethod]
    public void BaseUrlMustBeAbsoluteHttp()
    {
        var o = Valid();
        o.BaseUrl = "not a url";
        Assert.IsTrue(o.Validate().Any(p => p.Contains("PayPal:BaseUrl")));
        o.BaseUrl = "http://localhost:9999";
        Assert.AreEqual(0, o.Validate().Count);
    }

    [TestMethod]
    public void IdempotencyKeysAreStableAndScoped()
    {
        Assert.AreEqual(PayPalGateway.Hash("rf-", "1:k"), PayPalGateway.Hash("rf-", "1:k"));
        Assert.AreNotEqual(PayPalGateway.Hash("rf-", "1:k"), PayPalGateway.Hash("rf-", "2:k"));
        Assert.IsTrue(PayPalGateway.Hash("rf-", "1:k").Length <= 108);
    }

    [TestMethod]
    public void CardDtoNeverPrintsItsContents()
    {
        var c = new CardDto { Number = "4111111111111111", SecurityCode = "123" };
        Assert.IsFalse(c.ToString()!.Contains("4111"));
    }
}

using System.Collections.Generic;
using System.Text.Json;
using Microsoft.eShopWeb.PublicApi.Spinwheel;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.DebtEndpoints;

[TestClass]
public class DebtDetailsBodyBuilderTests
{
    private static string ToJson(object body) => JsonSerializer.Serialize(body,
        new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

    [TestMethod]
    public void CreditCard_AccountNumberAndExpiry_BuildsCardProfile()
    {
        var input = new DebtDetailsInput { AccountNumber = "4111111111111111", CardExpiry = "03/2028" };

        var ok = DebtDetailsBodyBuilder.TryBuild(DebtType.CreditCard, input, out var body, out var error);

        Assert.IsTrue(ok, error);
        var json = ToJson(body);
        StringAssert.Contains(json, "\"cardProfile\"");
        StringAssert.Contains(json, "\"accountNumber\":\"4111111111111111\"");
        StringAssert.Contains(json, "\"expirationDate\":{\"month\":\"03\",\"year\":\"2028\"}");
    }

    [TestMethod]
    public void CreditCard_WithBillingAddress_IsRejected()
    {
        var input = new DebtDetailsInput
        {
            AccountNumber = "4111111111111111",
            BillingAddress = new BillingAddressInput { Line1 = "1 Main", City = "SF", State = "CA", Zip = "94016" }
        };

        var ok = DebtDetailsBodyBuilder.TryBuild(DebtType.CreditCard, input, out _, out var error);

        Assert.IsFalse(ok);
        StringAssert.Contains(error, "billing address");
    }

    [TestMethod]
    public void CreditCard_NonDigitAccountNumber_IsRejected()
    {
        var input = new DebtDetailsInput { AccountNumber = "4111-1111" };

        var ok = DebtDetailsBodyBuilder.TryBuild(DebtType.CreditCard, input, out _, out var error);

        Assert.IsFalse(ok);
        StringAssert.Contains(error, "digits");
    }

    [TestMethod]
    public void CreditCard_BadExpiryFormat_IsRejected()
    {
        var input = new DebtDetailsInput { CardExpiry = "3/28" };

        var ok = DebtDetailsBodyBuilder.TryBuild(DebtType.CreditCard, input, out _, out var error);

        Assert.IsFalse(ok);
        StringAssert.Contains(error, "MM/YYYY");
    }

    [TestMethod]
    public void StudentLoan_AccountNumberAndBillingAddress_BuildsCreditorBlock()
    {
        var input = new DebtDetailsInput
        {
            AccountNumber = "3456789877",
            BillingAddress = new BillingAddressInput
            {
                Line1 = "123 Main Street",
                Line2 = "Unit 208",
                City = "San Francisco",
                State = "ca",
                Zip = "90211"
            }
        };

        var ok = DebtDetailsBodyBuilder.TryBuild(DebtType.StudentLoan, input, out var body, out var error);

        Assert.IsTrue(ok, error);
        var json = ToJson(body);
        StringAssert.Contains(json, "\"accountNumber\":\"3456789877\"");
        StringAssert.Contains(json, "\"creditor\"");
        StringAssert.Contains(json, "\"billingAddress\"");
        StringAssert.Contains(json, "\"addressLine1\":\"123 Main Street\"");
        StringAssert.Contains(json, "\"addressLine2\":\"Unit 208\"");
        StringAssert.Contains(json, "\"state\":\"CA\"");
        StringAssert.Contains(json, "\"zip\":\"90211\"");
    }

    [TestMethod]
    public void StudentLoan_WithCardExpiry_IsRejected()
    {
        var input = new DebtDetailsInput { AccountNumber = "1", CardExpiry = "03/2028" };

        var ok = DebtDetailsBodyBuilder.TryBuild(DebtType.StudentLoan, input, out _, out var error);

        Assert.IsFalse(ok);
        StringAssert.Contains(error, "card expiry");
    }

    [TestMethod]
    public void StudentLoan_InvalidState_IsRejected()
    {
        var input = new DebtDetailsInput
        {
            BillingAddress = new BillingAddressInput { Line1 = "1 Main", City = "SF", State = "ZZ", Zip = "94016" }
        };

        var ok = DebtDetailsBodyBuilder.TryBuild(DebtType.StudentLoan, input, out _, out var error);

        Assert.IsFalse(ok);
        StringAssert.Contains(error, "state");
    }

    [TestMethod]
    public void StudentLoan_BadZip_IsRejected()
    {
        var input = new DebtDetailsInput
        {
            BillingAddress = new BillingAddressInput { Line1 = "1 Main", City = "SF", State = "CA", Zip = "9401" }
        };

        var ok = DebtDetailsBodyBuilder.TryBuild(DebtType.StudentLoan, input, out _, out var error);

        Assert.IsFalse(ok);
        StringAssert.Contains(error, "ZIP");
    }

    [TestMethod]
    public void AutoLoan_AccountNumber_BuildsLiabilityProfile()
    {
        var input = new DebtDetailsInput { AccountNumber = "0045678901234" };

        var ok = DebtDetailsBodyBuilder.TryBuild(DebtType.AutoLoan, input, out var body, out var error);

        Assert.IsTrue(ok, error);
        var json = ToJson(body);
        StringAssert.Contains(json, "\"liabilityProfile\":{\"accountNumber\":\"0045678901234\"}");
    }

    [TestMethod]
    public void AutoLoan_WithBillingAddress_IsRejected()
    {
        var input = new DebtDetailsInput
        {
            AccountNumber = "1",
            BillingAddress = new BillingAddressInput { Line1 = "1 Main", City = "SF", State = "CA", Zip = "94016" }
        };

        var ok = DebtDetailsBodyBuilder.TryBuild(DebtType.AutoLoan, input, out _, out var error);

        Assert.IsFalse(ok);
        StringAssert.Contains(error, "billing address");
    }

    [TestMethod]
    public void Other_WithoutAccountNumber_IsRejected()
    {
        var input = new DebtDetailsInput { CardExpiry = "03/2028" };

        var ok = DebtDetailsBodyBuilder.TryBuild(DebtType.Other, input, out _, out _);

        Assert.IsFalse(ok);
    }

    [TestMethod]
    public void Empty_IsRejected()
    {
        var ok = DebtDetailsBodyBuilder.TryBuild(DebtType.StudentLoan, new DebtDetailsInput(), out _, out var error);

        Assert.IsFalse(ok);
        StringAssert.Contains(error, "No account details");
    }
}

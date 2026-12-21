using Microsoft.eShopWeb.PublicApi.DebtEndpoints;
using Microsoft.eShopWeb.PublicApi.Spinwheel;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.DebtEndpoints;

/// <summary>The checks made on a shopper's details before anything is sent to Spinwheel.</summary>
[TestClass]
public class DebtDetailsValidationTest
{
    private static int StatusOf(string type, DebtDetailsDto details)
    {
        try
        {
            DebtManager.Validate(type, details);
            return 200;
        }
        catch (DebtManagerException ex)
        {
            return ex.StatusCode;
        }
    }

    [TestMethod]
    public void CardTakesNumberAndExpiry()
    {
        var update = DebtManager.Validate(DebtTypes.CreditCard, new DebtDetailsDto { AccountNumber = "4111 1111-1111 1111", CardExpiry = "07/2029" });
        Assert.AreEqual("4111111111111111", update.AccountNumber);
        Assert.AreEqual("07", update.ExpiryMonth);
        Assert.AreEqual("2029", update.ExpiryYear);
    }

    [TestMethod]
    public void StudentLoanTakesBillingAddress()
    {
        var update = DebtManager.Validate(DebtTypes.StudentLoan, new DebtDetailsDto
        {
            BillingAddress = new BillingAddressDto { Line1 = "21 Pacific St", City = "Pittsfield", State = "ma", Zip = "01201-3918" },
        });
        Assert.AreEqual("MA", update.BillingAddress!.State.Value);
        Assert.AreEqual("01201", update.BillingAddress.Zip);
        Assert.AreEqual("3918", update.BillingAddress.ZipExtension);
    }

    [TestMethod]
    public void RefusesWhatTheDebtTypeCannotTake()
    {
        Assert.AreEqual(400, StatusOf(DebtTypes.CreditCard, new DebtDetailsDto { BillingAddress = new BillingAddressDto { Line1 = "x", City = "y", State = "MA", Zip = "01201" } }));
        Assert.AreEqual(400, StatusOf(DebtTypes.AutoLoan, new DebtDetailsDto { CardExpiry = "07/2029" }));
        Assert.AreEqual(400, StatusOf(DebtTypes.Other, new DebtDetailsDto()));
    }

    [TestMethod]
    public void RefusesMalformedValues()
    {
        Assert.AreEqual(400, StatusOf(DebtTypes.CreditCard, new DebtDetailsDto { CardExpiry = "7/29" }));
        Assert.AreEqual(400, StatusOf(DebtTypes.CreditCard, new DebtDetailsDto { CardExpiry = "13/2029" }));
        Assert.AreEqual(400, StatusOf(DebtTypes.CreditCard, new DebtDetailsDto { AccountNumber = "41x1" }));
        Assert.AreEqual(400, StatusOf(DebtTypes.StudentLoan, new DebtDetailsDto { BillingAddress = new BillingAddressDto { Line1 = "x", City = "y", State = "ZZ", Zip = "01201" } }));
        Assert.AreEqual(400, StatusOf(DebtTypes.StudentLoan, new DebtDetailsDto { BillingAddress = new BillingAddressDto { Line1 = "x", State = "MA", Zip = "01201" } }));
        Assert.AreEqual(400, StatusOf(DebtTypes.StudentLoan, new DebtDetailsDto { BillingAddress = new BillingAddressDto { Line1 = "x", City = "y", State = "MA", Zip = "1201" } }));
    }

    [TestMethod]
    [DataRow("CREDIT_CARD_NUMBER", "accountNumber")]
    [DataRow("ACCOUNT_NUMBER", "accountNumber")]
    [DataRow("BILLING_ADDRESS", "billingAddress")]
    [DataRow("EXPIRATION_DATE", "cardExpiry")]
    public void MapsSpinwheelFieldCodesToDetailNames(string field, string expected)
    {
        Assert.AreEqual(expected, DebtManager.DetailNameFor(field));
    }
}

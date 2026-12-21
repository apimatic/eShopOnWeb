using System.Text.Json;
using Microsoft.eShopWeb.PublicApi.DebtEndpoints;
using Microsoft.eShopWeb.PublicApi.Spinwheel;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.DebtEndpoints;

[TestClass]
public class DebtDetailsTranslatorTests
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private static string Body(SpinwheelLiabilityKind kind, DebtDetailsRequest details) =>
        JsonSerializer.Serialize(DebtDetailsTranslator.BuildUpdateBody(kind, details), Options);

    [TestMethod]
    public void CreditCardTakesDigitsOnlyNumberAndExpiry()
    {
        var body = Body(SpinwheelLiabilityKind.CreditCard,
            new DebtDetailsRequest { AccountNumber = "4111 1111-1111 1111", CardExpiry = "3/2028" });

        Assert.AreEqual("""{"cardProfile":{"accountNumber":"4111111111111111","expirationDate":{"month":"03","year":"2028"}}}""", body);
    }

    [TestMethod]
    public void StudentLoanTakesAccountNumberAndBillingAddress()
    {
        var body = Body(SpinwheelLiabilityKind.StudentLoan, new DebtDetailsRequest
        {
            AccountNumber = "3456789877",
            BillingAddress = new BillingAddressDto { Line1 = "123 Main Street", Line2 = "Unit 208", City = "San Francisco", State = "ca", Zip = "90211-1234" }
        });

        Assert.AreEqual("""{"accountNumber":"3456789877","creditor":{"billingAddress":{"addressLine1":"123 Main Street","addressLine2":"Unit 208","city":"San Francisco","state":"CA","zip":"90211","zipExtension":"1234"}}}""", body);
    }

    [TestMethod]
    public void OtherLoansTakeTheAccountNumberInTheLiabilityProfile()
    {
        Assert.AreEqual("""{"liabilityProfile":{"accountNumber":"0045678901234"}}""",
            Body(SpinwheelLiabilityKind.AutoLoan, new DebtDetailsRequest { AccountNumber = " 0045678901234 " }));
        Assert.AreEqual("""{"liabilityProfile":{"accountNumber":"77"}}""",
            Body(SpinwheelLiabilityKind.MiscellaneousLiability, new DebtDetailsRequest { AccountNumber = "77" }));
    }

    [DataTestMethod]
    [DataRow(SpinwheelLiabilityKind.CreditCard, null, null, null, "at least one")]
    [DataRow(SpinwheelLiabilityKind.CreditCard, "4111-abc", null, null, "digits only")]
    [DataRow(SpinwheelLiabilityKind.CreditCard, null, "13/2028", null, "MM/YYYY")]
    [DataRow(SpinwheelLiabilityKind.CreditCard, null, "03/28", null, "MM/YYYY")]
    [DataRow(SpinwheelLiabilityKind.AutoLoan, null, "03/2028", null, "only to credit cards")]
    [DataRow(SpinwheelLiabilityKind.CreditCard, null, null, "1 Main St", "only for student loans")]
    [DataRow(SpinwheelLiabilityKind.HomeLoan, null, null, "1 Main St", "only for student loans")]
    public void RejectsDetailsSpinwheelCannotTake(SpinwheelLiabilityKind kind, string? accountNumber, string? expiry, string? line1, string expected)
    {
        var details = new DebtDetailsRequest
        {
            AccountNumber = accountNumber,
            CardExpiry = expiry,
            BillingAddress = line1 is null ? null : new BillingAddressDto { Line1 = line1, City = "Austin", State = "TX", Zip = "73301" }
        };

        var ex = Assert.ThrowsException<DebtDetailsValidationException>(() => DebtDetailsTranslator.BuildUpdateBody(kind, details));
        StringAssert.Contains(ex.Message, expected);
    }

    [DataTestMethod]
    [DataRow(null, "Austin", "TX", "73301", "line1")]
    [DataRow("1 Main St", "Austin", "Texas", "73301", "state")]
    [DataRow("1 Main St", "Austin", "TX", "7330", "zip")]
    public void RejectsIncompleteBillingAddresses(string? line1, string? city, string? state, string? zip, string expected)
    {
        var details = new DebtDetailsRequest { BillingAddress = new BillingAddressDto { Line1 = line1, City = city, State = state, Zip = zip } };

        var ex = Assert.ThrowsException<DebtDetailsValidationException>(
            () => DebtDetailsTranslator.BuildUpdateBody(SpinwheelLiabilityKind.StudentLoan, details));
        StringAssert.Contains(ex.Message, expected);
    }
}

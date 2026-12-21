using System.Linq;
using System.Text.Json.Nodes;
using Microsoft.eShopWeb.PublicApi.DebtEndpoints;
using Microsoft.eShopWeb.PublicApi.Spinwheel;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.DebtEndpoints;

/// <summary>Checks the debt manager's own logic: request validation, request bodies, capability reading, error parsing.</summary>
[TestClass]
public class DebtLogicTest
{
    [TestMethod]
    public void RejectsDetailsWithNothingInThem()
    {
        var (details, error) = DebtDetails.Parse(new DebtDetailsDto());
        Assert.IsNull(details);
        Assert.IsNotNull(error);
    }

    [DataTestMethod]
    [DataRow("1/2028")]
    [DataRow("13/2028")]
    [DataRow("03/28")]
    [DataRow("2028-03")]
    public void RejectsCardExpiryNotInMonthYearFormat(string expiry)
    {
        var (details, error) = DebtDetails.Parse(new DebtDetailsDto { CardExpiry = expiry });
        Assert.IsNull(details);
        StringAssert.Contains(error, "MM/YYYY");
    }

    [TestMethod]
    public void BuildsCreditCardBodyWithAccountNumberAndExpiry()
    {
        var (details, _) = DebtDetails.Parse(new DebtDetailsDto { AccountNumber = "4111 1111-1111 1111", CardExpiry = "03/2028" });
        Assert.IsNull(details!.CheckAcceptedBy(DebtKind.CreditCard));

        var body = details.ToSpinwheelBody(DebtKind.CreditCard);

        Assert.AreEqual("4111111111111111", (string?)body["cardProfile"]!["accountNumber"]);
        Assert.AreEqual("03", (string?)body["cardProfile"]!["expirationDate"]!["month"]);
        Assert.AreEqual("2028", (string?)body["cardProfile"]!["expirationDate"]!["year"]);
    }

    [TestMethod]
    public void BuildsStudentLoanBodyWithBillingAddress()
    {
        var (details, _) = DebtDetails.Parse(new DebtDetailsDto
        {
            AccountNumber = "3456789877",
            BillingAddress = new BillingAddressDto { Line1 = "123 Main Street", Line2 = "Unit 208", City = "San Francisco", State = "ca", Zip = "90211-1234" }
        });
        Assert.IsNull(details!.CheckAcceptedBy(DebtKind.StudentLoan));

        var body = details.ToSpinwheelBody(DebtKind.StudentLoan);
        var address = body["creditor"]!["billingAddress"]!;

        Assert.AreEqual("3456789877", (string?)body["accountNumber"]);
        Assert.AreEqual("123 Main Street", (string?)address["addressLine1"]);
        Assert.AreEqual("Unit 208", (string?)address["addressLine2"]);
        Assert.AreEqual("CA", (string?)address["state"]);
        Assert.AreEqual("90211", (string?)address["zip"]);
        Assert.AreEqual("1234", (string?)address["zipExtension"]);
    }

    [TestMethod]
    public void BuildsLoanBodyWithAccountNumber()
    {
        var (details, _) = DebtDetails.Parse(new DebtDetailsDto { AccountNumber = "0045678901234" });
        var body = details!.ToSpinwheelBody(DebtKind.AutoLoan);
        Assert.AreEqual("0045678901234", (string?)body["liabilityProfile"]!["accountNumber"]);
    }

    [TestMethod]
    public void RefusesDetailsSpinwheelDoesNotTakeForTheDebtKind()
    {
        var (address, _) = DebtDetails.Parse(new DebtDetailsDto
        {
            BillingAddress = new BillingAddressDto { Line1 = "1 Main St", City = "Austin", State = "TX", Zip = "73301" }
        });
        var (expiry, _) = DebtDetails.Parse(new DebtDetailsDto { CardExpiry = "03/2028" });

        Assert.IsNotNull(address!.CheckAcceptedBy(DebtKind.CreditCard));
        Assert.IsNotNull(address.CheckAcceptedBy(DebtKind.HomeLoan));
        Assert.IsNotNull(expiry!.CheckAcceptedBy(DebtKind.StudentLoan));
        Assert.IsNull(address.CheckAcceptedBy(DebtKind.StudentLoan));
    }

    [TestMethod]
    public void RejectsIncompleteBillingAddress()
    {
        var (details, error) = DebtDetails.Parse(new DebtDetailsDto { BillingAddress = new BillingAddressDto { Line1 = "1 Main St" } });
        Assert.IsNull(details);
        StringAssert.Contains(error, "billingAddress");
    }

    [TestMethod]
    public void ReadsPayabilityAndMissingDetailsFromCapabilities()
    {
        // Capability objects as shown in Spinwheel's "Payment Process" guide.
        var needsNumber = JsonNode.Parse("""
            {"capabilities":{"payments":{"billPayment":{"availability":"FIELD_ERROR",
             "fieldErrors":[{"field":"CREDIT_CARD_NUMBER","error":"NOT_PRESENT"}]}}}}
            """)!.AsObject();
        var failedVerification = JsonNode.Parse("""
            {"capabilities":{"payments":{"billPayment":{"availability":"NOT_SUPPORTED","description":"ACCOUNT_NUMBER_VERIFICATION_FAILED"}}}}
            """)!.AsObject();
        var payable = JsonNode.Parse("""{"capabilities":{"payments":{"billPayment":{"availability":"SUPPORTED"}}}}""")!.AsObject();

        Assert.IsFalse(DebtProfileMapper.CanBePaid(needsNumber));
        CollectionAssert.AreEqual(new[] { "accountNumber" }, DebtProfileMapper.Missing(needsNumber).ToArray());
        CollectionAssert.AreEqual(new[] { "accountNumber" }, DebtProfileMapper.Missing(failedVerification).ToArray());
        Assert.IsTrue(DebtProfileMapper.CanBePaid(payable));
        Assert.AreEqual(0, DebtProfileMapper.Missing(payable).Count());
    }

    [DataTestMethod]
    [DataRow("CREDIT_CARD_NUMBER", "accountNumber")]
    [DataRow("ACCOUNT_NUMBER", "accountNumber")]
    [DataRow("BILLING_ADDRESS", "billingAddress")]
    [DataRow("EXPIRATION_DATE", "cardExpiry")]
    public void MapsFieldErrorsToDetailNames(string field, string expected)
    {
        Assert.AreEqual(expected, DebtProfileMapper.DetailForField(field));
    }

    [TestMethod]
    public void CombinesBaseUrlWithoutRewritingIt()
    {
        Assert.AreEqual("https://example.test/v1/users", SpinwheelClient.Combine("https://example.test", "/v1/users"));
        Assert.AreEqual("https://example.test/proxy/v1/users", SpinwheelClient.Combine("https://example.test/proxy/", "/v1/users"));
    }

    [TestMethod]
    public void ParsesEachSpinwheelErrorShape()
    {
        var envelope = SpinwheelClient.ParseError(404, """{"status":{"code":404,"desc":"CREDIT_CARD_NOT_FOUND","messages":[{"desc":"Credit card not found."}]}}""");
        var flat = SpinwheelClient.ParseError(403, """{"status":403,"error":"Secure endpoint access denied."}""");
        var code = SpinwheelClient.ParseError(500, """{"error":{"code":"INTERNAL_SERVER_ERROR"}}""");
        var notJson = SpinwheelClient.ParseError(502, "<html>bad gateway</html>");

        Assert.AreEqual("Credit card not found.", envelope.Reason);
        Assert.AreEqual("CREDIT_CARD_NOT_FOUND", envelope.Code);
        Assert.AreEqual("Secure endpoint access denied.", flat.Reason);
        Assert.AreEqual("INTERNAL_SERVER_ERROR", code.Code);
        StringAssert.Contains(notJson.Reason, "502");
    }

    [TestMethod]
    public void TranslatesSpinwheelFailuresToClientErrors()
    {
        Assert.AreEqual(404, DebtService.Translate(new SpinwheelException(404, "x"), "c").StatusCode);
        Assert.AreEqual(400, DebtService.Translate(new SpinwheelException(400, "x"), "c").StatusCode);
        Assert.AreEqual(424, DebtService.Translate(new SpinwheelException(403, "x"), "c").StatusCode);
        Assert.AreEqual(424, DebtService.Translate(new SpinwheelException(500, "x"), "c").StatusCode);
        Assert.AreEqual(424, DebtService.Translate(new SpinwheelException(null, "x"), "c").StatusCode);
    }
}

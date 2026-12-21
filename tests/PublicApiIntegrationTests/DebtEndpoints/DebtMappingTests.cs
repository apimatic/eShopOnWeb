using System.Linq;
using System.Text.Json;
using Microsoft.eShopWeb.PublicApi.DebtEndpoints;
using Microsoft.eShopWeb.PublicApi.Spinwheel;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.DebtEndpoints;

/// <summary>
/// Parsing/mapping checks. The JSON fragments are the capability-matrix and liability examples from
/// Spinwheel's documentation ("Using Direct Pay", "Real-Time Liability Data", "Retrieve a User").
/// </summary>
[TestClass]
public class DebtMappingTests
{
    private const string UserJson = """
    {
      "status": { "code": 200, "desc": "success" },
      "data": {
        "userId": "df6718e8-9d73-4ada-8930-969529da5a47",
        "creditCards": [{
          "creditCardId": "7025c075-e92d-46fa-85e5-ac31ca667079",
          "balanceDetails": { "outstandingBalance": 7000, "updatedOn": 1597753517524 },
          "statementSummary": { "statementBalance": 3194 },
          "capabilities": {
            "data": { "realtimeBalance": { "availability": "SUPPORTED" } },
            "payments": { "billPayment": { "availability": "FIELD_ERROR",
              "fieldErrors": [ { "field": "CREDIT_CARD_NUMBER", "error": "NOT_PRESENT" } ] } }
          }
        }],
        "studentLoans": [{
          "studentLoanId": "18cf0dcb-41ef-498b-b340-eef4f5e7fcb0",
          "balanceDetails": { "outstandingBalance": 3941.5 },
          "capabilities": { "payments": { "billPayment": { "availability": "SUPPORTED" } } }
        }],
        "autoLoans": [{
          "autoLoanId": "b7e2c054-9f3d-4a8b-8c1e-2d6f8a0b4c7e",
          "statementSummary": { "statementBalance": 7632 },
          "capabilities": { "payments": { "billPayment": { "availability": "NOT_SUPPORTED", "description": "ACCOUNT_NUMBER_VERIFICATION_FAILED" } } }
        }],
        "homeLoans": [{ "homeLoanId": "c9d4e167-0a5f-4c9d-8e2b-3f7a9b1c5d8a", "balanceDetails": { "outstandingBalance": 7469 } }],
        "personalLoans": [{ "personalLoanId": "f2e7b389-2c7d-4e1f-8a4c-5b9c1d3e7f0a", "balanceDetails": { "outstandingBalance": 2327 },
          "capabilities": { "payments": { "billPayment": { "availability": "NOT_SUPPORTED", "description": "INSTITUTION_NOT_SUPPORTED" } } } }],
        "miscellaneousLiabilities": [{ "miscellaneousLiabilityId": "e3d8c490-3d8e-4f2a-9b5d-6c0d2e4f8a1b", "balanceDetails": { "outstandingBalance": 80 } }],
        "bankAccounts": []
      }
    }
    """;

    private static SpinwheelUser ParseUser() =>
        JsonSerializer.Deserialize<SpinwheelEnvelope<SpinwheelUser>>(UserJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!.Data!;

    [TestMethod]
    public void MapsEveryLiabilityKindToOneDebtList()
    {
        var debts = DebtMapper.ToDtos(ParseUser());

        CollectionAssert.AreEqual(
            new[] { "creditCard", "studentLoan", "autoLoan", "homeLoan", "personalLoan", "other" },
            debts.Select(d => d.Type).ToArray());
        Assert.AreEqual(7000m, debts[0].Balance);
        Assert.AreEqual(3941.5m, debts[1].Balance);
        Assert.AreEqual(7632m, debts[2].Balance, "falls back to the statement balance");
    }

    [TestMethod]
    public void CanBePaidOnlyWhenBillPaymentIsSupported()
    {
        var debts = DebtMapper.ToDtos(ParseUser());

        Assert.IsFalse(debts[0].CanBePaid);
        Assert.IsTrue(debts[1].CanBePaid);
        Assert.IsFalse(debts[2].CanBePaid);
        Assert.IsFalse(debts[3].CanBePaid, "no capability matrix means not payable");
    }

    [TestMethod]
    public void MissingListsTheDetailsSpinwheelAsksFor()
    {
        var debts = DebtMapper.ToDtos(ParseUser());

        CollectionAssert.AreEqual(new[] { "accountNumber" }, debts[0].Missing);
        Assert.AreEqual(0, debts[1].Missing.Count);
        CollectionAssert.AreEqual(new[] { "accountNumber" }, debts[2].Missing, "ACCOUNT_NUMBER_VERIFICATION_FAILED is fixed by a new account number");
        Assert.AreEqual(0, debts[4].Missing.Count, "an unsupported institution needs nothing from the shopper");
    }

    [TestMethod]
    public void OnlyCreditCardsWithSupportedRealtimeBalanceAreRefreshable()
    {
        var refreshable = DebtMapper.Flatten(ParseUser()).Where(DebtMapper.SupportsBalanceRefresh).Select(d => d.DebtId).ToList();

        CollectionAssert.AreEqual(new[] { "7025c075-e92d-46fa-85e5-ac31ca667079" }, refreshable);
    }

    [TestMethod]
    public void MapsSpinwheelFieldNamesToDetailNames()
    {
        Assert.AreEqual("accountNumber", DebtMapper.DetailName("CREDIT_CARD_NUMBER"));
        Assert.AreEqual("accountNumber", DebtMapper.DetailName("ACCOUNT_NUMBER"));
        Assert.AreEqual("billingAddress", DebtMapper.DetailName("BILLING_ADDRESS"));
        Assert.AreEqual("cardExpiry", DebtMapper.DetailName("EXPIRATION_DATE"));
        Assert.IsNull(DebtMapper.DetailName("SOMETHING_ELSE"));
    }

    [TestMethod]
    public void ExtractsReasonsFromEverySpinwheelErrorShape()
    {
        Assert.AreEqual("Credit card [creditCardId=x] not found.", SpinwheelClient.ExtractReason(
            """{"status":{"code":404,"desc":"CREDIT_CARD_NOT_FOUND","messages":[{"desc":"Credit card [creditCardId=x] not found."}]}}"""));
        Assert.AreEqual("User not found", SpinwheelClient.ExtractReason("""{"status":{"code":404,"desc":"User not found","messages":[]}}"""));
        Assert.AreEqual("Endpoint access denied.", SpinwheelClient.ExtractReason("""{"status":403,"error":"Endpoint access denied."}"""));
        Assert.AreEqual("INTERNAL_SERVER_ERROR", SpinwheelClient.ExtractReason("""{"error":{"code":"INTERNAL_SERVER_ERROR"}}"""));
        Assert.IsNull(SpinwheelClient.ExtractReason("<html>bad gateway</html>"));
    }
}

using System.Linq;
using System.Text.Json;
using Microsoft.eShopWeb.PublicApi.Spinwheel;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.DebtEndpoints;

[TestClass]
public class SpinwheelDebtParserTests
{
    // Mirrors the shape of a Spinwheel GET /v1/users "data" object.
    private const string SampleData = @"
    {
      ""userId"": ""u-1"",
      ""creditCards"": [
        {
          ""creditCardId"": ""cc-1"",
          ""balanceDetails"": { ""outstandingBalance"": 2500.50 },
          ""capabilities"": {
            ""payments"": { ""billPayment"": { ""availability"": ""SUPPORTED"" } },
            ""data"": { ""realtimeBalance"": { ""availability"": ""SUPPORTED"" } }
          }
        }
      ],
      ""studentLoans"": [
        {
          ""studentLoanId"": ""sl-1"",
          ""balanceDetails"": { ""outstandingBalance"": 10000 },
          ""capabilities"": {
            ""payments"": {
              ""billPayment"": {
                ""availability"": ""FIELD_ERROR"",
                ""fieldErrors"": [ { ""field"": ""ACCOUNT_NUMBER"", ""error"": ""NOT_PRESENT"" } ]
              }
            },
            ""data"": { ""realtimeBalance"": { ""availability"": ""NOT_SUPPORTED"" } }
          }
        }
      ],
      ""autoLoans"": [
        {
          ""autoLoanId"": ""al-1"",
          ""balanceDetails"": { ""outstandingBalance"": 7000 },
          ""capabilities"": {
            ""payments"": { ""billPayment"": { ""availability"": ""NOT_SUPPORTED"" } },
            ""data"": { ""realtimeBalance"": { ""availability"": ""NOT_SUPPORTED"" } }
          }
        }
      ],
      ""miscellaneousLiabilities"": [
        {
          ""miscellaneousLiabilityId"": ""misc-1"",
          ""balanceDetails"": { ""outstandingBalance"": 123 },
          ""capabilities"": {
            ""payments"": {
              ""billPayment"": {
                ""availability"": ""FIELD_ERROR"",
                ""fieldErrors"": [
                  { ""field"": ""CREDIT_CARD_NUMBER"", ""error"": ""NOT_PRESENT"" },
                  { ""field"": ""ACCOUNT_NUMBER"", ""error"": ""INVALID"" }
                ]
              }
            }
          }
        }
      ]
    }";

    private static System.Collections.Generic.IReadOnlyList<SpinwheelDebt> Parse()
    {
        using var document = JsonDocument.Parse(SampleData);
        return SpinwheelDebtParser.ParseUserData(document.RootElement);
    }

    [TestMethod]
    public void ParsesEveryLiabilityType()
    {
        var debts = Parse();
        Assert.AreEqual(4, debts.Count);
    }

    [TestMethod]
    public void CreditCard_IsPayableAndRefreshable()
    {
        var card = Parse().Single(d => d.DebtId == "cc-1");
        Assert.AreEqual(DebtType.CreditCard, card.Type);
        Assert.AreEqual(2500.50m, card.Balance);
        Assert.IsTrue(card.CanBePaid);
        Assert.AreEqual(0, card.Missing.Count);
        Assert.IsTrue(card.SupportsBalanceRefresh);
    }

    [TestMethod]
    public void StudentLoan_ReportsMissingAccountNumber()
    {
        var loan = Parse().Single(d => d.DebtId == "sl-1");
        Assert.AreEqual(DebtType.StudentLoan, loan.Type);
        Assert.IsFalse(loan.CanBePaid);
        CollectionAssert.AreEqual(new[] { "accountNumber" }, loan.Missing.ToArray());
        Assert.IsFalse(loan.SupportsBalanceRefresh);
    }

    [TestMethod]
    public void AutoLoan_NotSupported_HasNoMissingFields()
    {
        var loan = Parse().Single(d => d.DebtId == "al-1");
        Assert.IsFalse(loan.CanBePaid);
        Assert.AreEqual(0, loan.Missing.Count);
    }

    [TestMethod]
    public void Miscellaneous_MapsToOther_AndDedupesMissing()
    {
        var misc = Parse().Single(d => d.DebtId == "misc-1");
        Assert.AreEqual(DebtType.Other, misc.Type);
        // Both CREDIT_CARD_NUMBER and ACCOUNT_NUMBER collapse to a single "accountNumber".
        CollectionAssert.AreEqual(new[] { "accountNumber" }, misc.Missing.ToArray());
    }

    [TestMethod]
    public void EmptyData_YieldsNoDebts()
    {
        using var document = JsonDocument.Parse(@"{ ""userId"": ""u"", ""creditCards"": [] }");
        var debts = SpinwheelDebtParser.ParseUserData(document.RootElement);
        Assert.AreEqual(0, debts.Count);
    }
}

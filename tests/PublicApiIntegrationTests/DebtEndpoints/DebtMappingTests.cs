using System.Collections.Generic;
using Microsoft.eShopWeb.PublicApi.DebtEndpoints.Spinwheel;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SpinwheelApi.Models;

namespace PublicApiIntegrationTests.DebtEndpoints;

/// <summary>Pure unit tests for the debt projection helpers (no network).</summary>
[TestClass]
public class DebtMappingTests
{
    [DataTestMethod]
    [DataRow("ACCOUNT_NUMBER", "accountNumber")]
    [DataRow("CREDIT_CARD_NUMBER", "accountNumber")]
    [DataRow("account_number", "accountNumber")]
    [DataRow("CARD_EXPIRATION_DATE", "cardExpiry")]
    [DataRow("EXPIRATION_DATE", "cardExpiry")]
    [DataRow("BILLING_ADDRESS", "billingAddress")]
    [DataRow("ZIP_CODE", "billingAddress")]
    [DataRow("BILLING_STATE", "billingAddress")]
    public void MapFieldCode_MapsKnownCodesToFeatureNames(string code, string expected)
    {
        Assert.AreEqual(expected, DebtMapping.MapFieldCode(code));
    }

    [TestMethod]
    public void MapFieldCode_PassesUnknownCodeThroughVerbatim()
    {
        Assert.AreEqual("SOME_FUTURE_CODE", DebtMapping.MapFieldCode("SOME_FUTURE_CODE"));
    }

    [TestMethod]
    public void MapMissing_DeduplicatesAndPreservesOrder()
    {
        var fieldErrors = new List<FieldError>
        {
            new() { Field = "CREDIT_CARD_NUMBER", Error = "x" },
            new() { Field = "ACCOUNT_NUMBER", Error = "x" },     // also maps to accountNumber -> deduped
            new() { Field = "CARD_EXPIRATION_DATE", Error = "x" }
        };

        var missing = DebtMapping.MapMissing(fieldErrors);

        CollectionAssert.AreEqual(new List<string> { "accountNumber", "cardExpiry" }, missing);
    }

    [TestMethod]
    public void MapMissing_NullOrEmpty_ReturnsEmpty()
    {
        Assert.AreEqual(0, DebtMapping.MapMissing(null).Count);
        Assert.AreEqual(0, DebtMapping.MapMissing(new List<FieldError>()).Count);
    }

    [DataTestMethod]
    [DataRow(DebtType.CreditCard, "creditCard")]
    [DataRow(DebtType.StudentLoan, "studentLoan")]
    [DataRow(DebtType.AutoLoan, "autoLoan")]
    [DataRow(DebtType.HomeLoan, "homeLoan")]
    [DataRow(DebtType.PersonalLoan, "personalLoan")]
    [DataRow(DebtType.Other, "other")]
    public void TypeName_MapsEveryDebtType(DebtType type, string expected)
    {
        Assert.AreEqual(expected, DebtMapping.TypeName(type));
    }
}

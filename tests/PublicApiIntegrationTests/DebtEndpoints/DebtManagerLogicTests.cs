using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.DebtEndpoints;
using Microsoft.eShopWeb.PublicApi.DebtManager;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SpinwheelApi.Models;
using SpinwheelApi.Models.Enums;

namespace PublicApiIntegrationTests.DebtEndpoints;

/// <summary>The debt manager's own rules, with no Spinwheel call involved.</summary>
[TestClass]
public class DebtManagerLogicTests
{
    [TestMethod]
    public void ParsesCardExpiryIntoMonthAndYear()
    {
        var result = DebtDetailsValidator.Parse(new DebtDetailsInput { CardExpiry = "07/2028" });
        Assert.IsNull(result.Error);
        Assert.AreEqual(new CardExpiry("07", "2028"), result.Details!.CardExpiry);
    }

    [DataTestMethod]
    [DataRow("7/2028")]
    [DataRow("13/2028")]
    [DataRow("07/28")]
    [DataRow("2028-07")]
    public void RefusesMalformedCardExpiry(string expiry)
    {
        Assert.IsNotNull(DebtDetailsValidator.Parse(new DebtDetailsInput { CardExpiry = expiry }).Error);
    }

    [TestMethod]
    public void ParsesZipPlusFourAndState()
    {
        var result = DebtDetailsValidator.Parse(new DebtDetailsInput
        {
            BillingAddress = new BillingAddressInput { Line1 = "21 Pacific St", City = "Pittsfield", State = "ma", Zip = "01201-3918" },
        });
        Assert.IsNull(result.Error);
        var address = result.Details!.BillingAddress!;
        Assert.AreEqual("01201", address.Zip);
        Assert.AreEqual("3918", address.ZipExtension);
        Assert.AreEqual(State.Ma, address.State);
    }

    [TestMethod]
    public void RefusesEmptyDetails()
    {
        Assert.IsNotNull(DebtDetailsValidator.Parse(new DebtDetailsInput()).Error);
        Assert.IsNotNull(DebtDetailsValidator.Parse(null).Error);
    }

    [TestMethod]
    public void StripsSpacesAndDashesFromAccountNumbers()
    {
        var result = DebtDetailsValidator.Parse(new DebtDetailsInput { AccountNumber = "4111 1111-1111 1111" });
        Assert.AreEqual("4111111111111111", result.Details!.AccountNumber);
    }

    [TestMethod]
    public void RefusesDetailsADebtTypeDoesNotTake()
    {
        var expiry = DebtDetailsValidator.Parse(new DebtDetailsInput { CardExpiry = "01/2030" }).Details!;
        Assert.IsNotNull(DebtDetailsValidator.CheckFitsDebt(expiry, DebtKind.AutoLoan));
        Assert.IsNull(DebtDetailsValidator.CheckFitsDebt(expiry, DebtKind.CreditCard));

        var shortCard = DebtDetailsValidator.Parse(new DebtDetailsInput { AccountNumber = "12345" }).Details!;
        Assert.IsNotNull(DebtDetailsValidator.CheckFitsDebt(shortCard, DebtKind.CreditCard));
        Assert.IsNull(DebtDetailsValidator.CheckFitsDebt(shortCard, DebtKind.PersonalLoan));
    }

    [DataTestMethod]
    [DataRow("CREDIT_CARD_NUMBER", DetailNames.AccountNumber)]
    [DataRow("ACCOUNT_NUMBER", DetailNames.AccountNumber)]
    [DataRow("EXPIRATION_DATE", DetailNames.CardExpiry)]
    [DataRow("BILLING_ADDRESS", DetailNames.BillingAddress)]
    [DataRow("SOMETHING_ELSE", null)]
    public void MapsSpinwheelFieldErrorsToDetailNames(string field, string? expected)
    {
        Assert.AreEqual(expected, DebtMapper.DetailNameFor(field));
    }

    [TestMethod]
    public void MissingDetailsComeFromTheBillPaymentCapability()
    {
        var fieldError = new Capability
        {
            Availability = Availability.FieldError,
            FieldErrors =
            [
                new FieldError { Field = "CREDIT_CARD_NUMBER", Error = "NOT_PRESENT" },
                new FieldError { Field = "CREDIT_CARD_NUMBER", Error = "INVALID" },
            ],
        };
        CollectionAssert.AreEqual(new[] { DetailNames.AccountNumber }, DebtMapper.MissingDetails("d1", fieldError, null).ToArray());

        var supported = new Capability { Availability = Availability.Supported };
        Assert.AreEqual(0, DebtMapper.MissingDetails("d1", supported, null).Count);
        Assert.AreEqual(0, DebtMapper.MissingDetails("d1", null, null).Count);
    }

    [TestMethod]
    public async Task KeyedLocksSerializeOneKeyAndForgetIdleKeys()
    {
        var locks = new KeyedLocks();
        var first = await locks.AcquireAsync("k", CancellationToken.None);
        var second = locks.AcquireAsync("k", CancellationToken.None);
        var other = await locks.AcquireAsync("other", CancellationToken.None);

        Assert.IsFalse(second.IsCompleted, "a second caller of the same key waits its turn");
        first.Dispose();
        (await second).Dispose();
        other.Dispose();

        Assert.AreEqual(0, locks.ActiveKeys, "no entry outlives its callers");
    }

    [TestMethod]
    public async Task KeyedLocksReleaseACancelledWaiter()
    {
        var locks = new KeyedLocks();
        using var held = await locks.AcquireAsync("k", CancellationToken.None);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        try
        {
            using var never = await locks.AcquireAsync("k", cts.Token);
            Assert.Fail("the waiter should have been cancelled");
        }
        catch (OperationCanceledException)
        {
        }
        Assert.AreEqual(1, locks.ActiveKeys);
    }
}

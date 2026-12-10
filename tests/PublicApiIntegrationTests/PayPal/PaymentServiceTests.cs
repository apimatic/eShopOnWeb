using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.PayPal;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.PayPal;

/// <summary>A scripted PayPal: no network, records every call.</summary>
internal sealed class FakeGateway : IPayPalGateway
{
    public string Currency => "USD";
    public string FormatMoney(decimal a) => a.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
    public List<string> Calls { get; } = new();
    public int RefundCalls => Calls.Count(c => c.StartsWith("refund"));
    public int CaptureCalls => Calls.Count(c => c.StartsWith("capture"));
    public Func<SearchPage>? OnSearch { get; set; }
    public Func<int, SearchPage>? SearchByPage { get; set; }
    public Exception? ReauthFails { get; set; }
    public DateTimeOffset AuthCreated { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset AuthExpires { get; set; } = DateTimeOffset.UtcNow.AddDays(29);

    private decimal _total;
    public Task<string> CreateOrderAsync(int id, decimal total, string invoiceId, string req, CancellationToken ct) { _total = total; Calls.Add($"create:{total}"); return Task.FromResult("PPORDER" + id); }
    public Task<AuthorizationResult> AuthorizeOrderAsync(string o, CardInput? card, string? vault, string req, CancellationToken ct)
    {
        Calls.Add(vault is null ? "authorize:card" : $"authorize:vault:{vault}");
        return Task.FromResult(new AuthorizationResult(o, "AUTH1", "CREATED", _total, AuthCreated, AuthExpires, "VISA", "1111"));
    }
    public Task<AuthorizationResult?> FindAuthorizationAsync(string o, CancellationToken ct) => Task.FromResult<AuthorizationResult?>(null);
    public Task<CaptureResult?> FindCaptureAsync(string o, CancellationToken ct) => Task.FromResult<CaptureResult?>(null);
    public Task<AuthorizationResult> GetAuthorizationAsync(string id, CancellationToken ct) =>
        Task.FromResult(new AuthorizationResult("", id, "CREATED", 39.00m, AuthCreated, AuthExpires, null, null));
    public Task<AuthorizationResult> ReauthorizeAsync(string id, decimal amount, string req, CancellationToken ct)
    {
        Calls.Add("reauthorize");
        if (ReauthFails is not null) throw ReauthFails;
        return Task.FromResult(new AuthorizationResult("", "AUTH2", "CREATED", amount, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(29), null, null));
    }
    public Task<CaptureResult> CaptureAsync(string authId, decimal amount, string req, CancellationToken ct)
    {
        Calls.Add($"capture:{authId}:{amount}");
        return Task.FromResult(new CaptureResult("CAP1", "COMPLETED", amount, 1.50m, amount - 1.50m));
    }
    public Task<CaptureResult> GetCaptureAsync(string id, CancellationToken ct) => Task.FromResult(new CaptureResult(id, "COMPLETED", 39m, 1.50m, 37.50m));
    public Task<string> VoidAsync(string authId, string req, CancellationToken ct) { Calls.Add("void"); return Task.FromResult("VOIDED"); }
    public Task<RefundResult> RefundAsync(string cap, decimal? amount, string req, string customId, CancellationToken ct)
    {
        Calls.Add($"refund:{amount}:{req}");
        return Task.FromResult(new RefundResult("REF" + RefundCalls, "COMPLETED", amount));
    }
    public Task<SavedCardResult> SaveCardAsync(CardInput c, string cust, string req, CancellationToken ct) { Calls.Add("savecard"); return Task.FromResult(new SavedCardResult("TOKEN1", "VISA", "1111", "2030-12")); }
    public Task DeleteSavedCardAsync(string t, CancellationToken ct) { Calls.Add("deletecard"); return Task.CompletedTask; }
    public Task<SearchPage> SearchTransactionsAsync(DateTimeOffset s, DateTimeOffset e, int page, int size, CancellationToken ct)
    {
        Calls.Add($"search:{s:yyyyMMdd}-{e:yyyyMMdd}:p{page}");
        return Task.FromResult(SearchByPage is not null ? SearchByPage(page) : OnSearch!());
    }
}

[TestClass]
public class PaymentServiceTests
{
    private static CardInput Card() => new() { Number = "4111111111111111", Expiry = "2030-12", SecurityCode = "123" };

    private static (CatalogContext Db, FakeGateway Gw, OrderPaymentService Svc, PaymentMethodService Cards) Create()
    {
        var db = new CatalogContext(new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        db.CatalogItems.Add(new CatalogItem(1, 1, "d", "Mug", 19.50m, "http://x/y.png"));
        db.SaveChanges();
        var gw = new FakeGateway();
        var cards = new PaymentMethodService(db, gw, NullLogger<PaymentMethodService>.Instance);
        return (db, gw, new OrderPaymentService(db, gw, cards, NullLogger<OrderPaymentService>.Instance), cards);
    }

    private static async Task<int> FulfilledOrder(OrderPaymentService svc, string buyer = "alice")
    {
        var order = await svc.PlaceAsync(buyer, new[] { new OrderLineRequest(1, 2) }, null, default);
        await svc.PayAsync(buyer, order.OrderId, Card(), null, default);
        await svc.FulfilAsync(order.OrderId, default);
        return order.OrderId;
    }

    [TestMethod]
    public async Task PayHoldsExactTotalAndRepeatedPayAuthorizesOnce()
    {
        var (_, gw, svc, _) = Create();
        var order = await svc.PlaceAsync("alice", new[] { new OrderLineRequest(1, 2) }, null, default);
        Assert.AreEqual(39.00m, order.Total);
        await svc.PayAsync("alice", order.OrderId, Card(), null, default);
        await svc.PayAsync("alice", order.OrderId, Card(), null, default);
        Assert.AreEqual(1, gw.Calls.Count(c => c.StartsWith("authorize")));
        Assert.IsTrue(gw.Calls.Contains("create:39.00"));
    }

    [TestMethod]
    public async Task OnlyTheOwnerSeesOrActsOnAnOrder()
    {
        var (_, _, svc, _) = Create();
        var order = await svc.PlaceAsync("alice", new[] { new OrderLineRequest(1, 1) }, null, default);
        var ex = await Assert.ThrowsExceptionAsync<PaymentException>(() => svc.PayAsync("mallory", order.OrderId, Card(), null, default));
        Assert.AreEqual(404, ex.StatusCode);
        Assert.AreEqual(0, (await svc.MyOrdersAsync("mallory", default)).Count);
    }

    [TestMethod]
    public async Task FulfilCapturesOnceAndRecordsFeeAndNet()
    {
        var (_, gw, svc, _) = Create();
        var id = await FulfilledOrder(svc);
        await svc.FulfilAsync(id, default);
        Assert.AreEqual(1, gw.CaptureCalls);
        var payment = (await svc.MyOrdersAsync("alice", default)).Single().Payment!;
        Assert.AreEqual(39.00m, payment.CapturedAmount);
        Assert.AreEqual(1.50m, payment.PayPalFee);
        Assert.AreEqual(37.50m, payment.NetAmount);
    }

    [TestMethod]
    public async Task StaleAuthorizationIsRenewedBeforeCapture()
    {
        var (_, gw, svc, _) = Create();
        var order = await svc.PlaceAsync("alice", new[] { new OrderLineRequest(1, 2) }, null, default);
        await svc.PayAsync("alice", order.OrderId, Card(), null, default);
        gw.AuthCreated = DateTimeOffset.UtcNow.AddDays(-10); // past the honor period
        await svc.FulfilAsync(order.OrderId, default);
        CollectionAssert.AreEqual(new[] { "reauthorize" }, gw.Calls.Where(c => c == "reauthorize").ToArray());
        Assert.IsTrue(gw.Calls.Any(c => c.StartsWith("capture:AUTH2")));
    }

    [TestMethod]
    public async Task ExpiredAndNotRenewableAuthorizationGivesActionableError()
    {
        var (_, gw, svc, _) = Create();
        var order = await svc.PlaceAsync("alice", new[] { new OrderLineRequest(1, 2) }, null, default);
        await svc.PayAsync("alice", order.OrderId, Card(), null, default);
        gw.AuthExpires = DateTimeOffset.UtcNow.AddDays(-1);
        gw.ReauthFails = new PayPalGatewayException(PayPalFailure.Rejected, "no", 422, "AUTHORIZATION_NOT_RENEWABLE");
        var ex = await Assert.ThrowsExceptionAsync<PaymentException>(() => svc.FulfilAsync(order.OrderId, default));
        Assert.AreEqual(409, ex.StatusCode);
        StringAssert.Contains(ex.Message, "pay again");
        Assert.AreEqual(0, gw.CaptureCalls);
    }

    [TestMethod]
    public async Task CancelBeforeFulfilmentVoidsAndNothingIsCaptured()
    {
        var (_, gw, svc, _) = Create();
        var order = await svc.PlaceAsync("alice", new[] { new OrderLineRequest(1, 1) }, null, default);
        await svc.PayAsync("alice", order.OrderId, Card(), null, default);
        await svc.CancelAsync(order.OrderId, default);
        Assert.IsTrue(gw.Calls.Contains("void"));
        Assert.AreEqual(0, gw.CaptureCalls);
        await Assert.ThrowsExceptionAsync<PaymentException>(() => svc.FulfilAsync(order.OrderId, default));
    }

    [TestMethod]
    public async Task RefundsNeverExceedCaptureAndSameKeyRefundsOnce()
    {
        var (_, gw, svc, _) = Create();
        var id = await FulfilledOrder(svc);
        var first = await svc.RefundAsync("alice", id, 10m, "k1", default);
        var again = await svc.RefundAsync("alice", id, 10m, "k1", default);
        Assert.AreEqual(first.RefundId, again.RefundId);
        Assert.AreEqual(1, gw.RefundCalls);

        await svc.RefundAsync("alice", id, 5m, "k2", default); // a distinct partial refund is legitimate
        Assert.AreEqual(2, gw.RefundCalls);

        var ex = await Assert.ThrowsExceptionAsync<PaymentException>(() => svc.RefundAsync("alice", id, 30m, "k3", default));
        Assert.AreEqual(422, ex.StatusCode);

        var rest = await svc.RefundAsync("alice", id, null, "k4", default);
        Assert.AreEqual(24m, rest.Amount);
        Assert.AreEqual("Refunded", rest.OrderStatus);
        await Assert.ThrowsExceptionAsync<PaymentException>(() => svc.RefundAsync("alice", id, 1m, "k5", default));
    }

    [TestMethod]
    public async Task SavedCardsAreOwnedAndUnusableAfterDelete()
    {
        var (_, gw, svc, cards) = Create();
        var card = await cards.SaveAsync("alice", Card(), "c1", default);
        Assert.AreEqual("1111", card.Last4);
        Assert.AreEqual(1, (await cards.ListAsync("alice", default)).Count);
        Assert.AreEqual(0, (await cards.ListAsync("mallory", default)).Count);
        await Assert.ThrowsExceptionAsync<PaymentException>(() => cards.DeleteAsync("mallory", card.PaymentMethodId, default));

        var order = await svc.PlaceAsync("alice", new[] { new OrderLineRequest(1, 1) }, null, default);
        var stolen = await svc.PlaceAsync("mallory", new[] { new OrderLineRequest(1, 1) }, null, default);
        await Assert.ThrowsExceptionAsync<PaymentException>(() => svc.PayAsync("mallory", stolen.OrderId, null, card.PaymentMethodId, default));
        await svc.PayAsync("alice", order.OrderId, null, card.PaymentMethodId, default);
        Assert.IsTrue(gw.Calls.Contains("authorize:vault:TOKEN1"));

        await cards.DeleteAsync("alice", card.PaymentMethodId, default);
        Assert.AreEqual(0, (await cards.ListAsync("alice", default)).Count);
        var next = await svc.PlaceAsync("alice", new[] { new OrderLineRequest(1, 1) }, null, default);
        await Assert.ThrowsExceptionAsync<PaymentException>(() => svc.PayAsync("alice", next.OrderId, null, card.PaymentMethodId, default));
    }

    [TestMethod]
    public async Task ReconciliationWalksEveryPageAndWindowAndMatchesBothWays()
    {
        var (db, gw, svc, _) = Create();
        var id = await FulfilledOrder(svc); // capture id CAP1 recorded locally, captured "now"
        var rec = new ReconciliationService(db, gw, NullLogger<ReconciliationService>.Instance);

        TransactionRow Row(string tid, string? reference = null) => new(tid, reference, null, null, null, "T0006", "S", 1m, "USD", null, DateTimeOffset.UtcNow);
        gw.SearchByPage = p => p switch
        {
            1 => new SearchPage(new[] { Row("CAP1"), Row("X1") }, 1, 3),
            2 => new SearchPage(new[] { Row("X2") }, 2, 3),
            _ => new SearchPage(new[] { Row("X3") }, 3, 3)
        };

        var from = DateTimeOffset.UtcNow.AddDays(-70);
        var report = await rec.ReconcileAsync(from, DateTimeOffset.UtcNow.AddHours(1), default);

        Assert.AreEqual(3, report.Windows, "70 days need 3 windows of at most 30 days");
        Assert.AreEqual(9, report.PagesRead, "3 pages in each of 3 windows");
        Assert.IsTrue(report.Complete);
        Assert.AreEqual(4, report.PayPalTransactionCount); // de-duplicated across windows
        Assert.AreEqual(1, report.MatchedCount);
        Assert.AreEqual(id, report.PayPalTransactions.Single(t => t.TransactionId == "CAP1").OrderId);
        Assert.AreEqual(3, report.NotInEShop.Count);
        Assert.AreEqual(0, report.NotAtPayPal.Count);

        // eShop knows a capture that PayPal's record lacks
        gw.SearchByPage = _ => new SearchPage(new[] { Row("Y1") }, 1, 1);
        var missing = await rec.ReconcileAsync(from, DateTimeOffset.UtcNow.AddHours(1), default);
        Assert.AreEqual("CAP1", missing.NotAtPayPal.Single().PayPalId);
    }

    [TestMethod]
    public async Task ReconciliationReportsPartialWhenPayPalFailsMidWalk()
    {
        var (db, gw, _, _) = Create();
        var rec = new ReconciliationService(db, gw, NullLogger<ReconciliationService>.Instance);
        gw.SearchByPage = p => p == 1
            ? new SearchPage(Array.Empty<TransactionRow>(), 1, 2)
            : throw new PayPalGatewayException(PayPalFailure.UnknownOutcome, "down");
        var report = await rec.ReconcileAsync(DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow, default);
        Assert.IsFalse(report.Complete);
        Assert.IsTrue(report.Warnings.Count > 0);
    }

    [TestMethod]
    public void CardDetailsAreNormalisedAndNeverPrinted()
    {
        var req = new CardDetailsRequest { Number = "4111 1111-1111 1111", Expiry = "12/30", SecurityCode = "123" };
        var input = req.ToInput();
        Assert.AreEqual("4111111111111111", input.Number);
        Assert.AreEqual("2030-12", input.Expiry);
        Assert.IsFalse(req.ToString().Contains("4111"));
        Assert.IsFalse(input.ToString().Contains("4111"));
        Assert.ThrowsException<PaymentException>(() => new CardDetailsRequest { Number = "12", Expiry = "2030-12" }.ToInput());
    }

    [TestMethod]
    public void MissingPayPalSettingsFailValidationByKeyName()
    {
        var result = new PayPalOptionsValidator().Validate(null, new PayPalOptions { ClientId = " ", Environment = "sandbox", Currency = "USD" });
        Assert.IsTrue(result.Failed);
        var text = string.Join(" ", result.Failures!);
        StringAssert.Contains(text, "PayPal:ClientId");
        StringAssert.Contains(text, "PayPal:ClientSecret");
    }
}

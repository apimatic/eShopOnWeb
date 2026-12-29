using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.Payments;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.PaymentTests;

internal class FakeClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => Now;
}

internal class FakeGateway : IPayPalGateway
{
    public List<string> Calls { get; } = new();
    public bool CaptureRefusesFirst { get; set; }
    public bool ReauthRefuses { get; set; }
    public List<TxnLine> Lines { get; } = new();
    public decimal? LastRefund { get; private set; }

    public Task<AuthorizationResult> AuthorizeAsync(string requestId, string referenceId, decimal amount, string currency, string? vaultId, CardInput? card, CancellationToken ct)
    {
        Calls.Add("authorize:" + MoneyFormat.ToWire(amount, currency));
        return Task.FromResult(new AuthorizationResult("PO1", "AUTH1", "CREATED", new DateTimeOffset(2026, 1, 30, 0, 0, 0, TimeSpan.Zero), amount, "VISA", "1111"));
    }
    public Task<AuthorizationResult?> FindAuthorizationAsync(string payPalOrderId, CancellationToken ct) => Task.FromResult<AuthorizationResult?>(null);
    public Task<AuthInfo> GetAuthorizationAsync(string authorizationId, CancellationToken ct) => Task.FromResult(new AuthInfo(authorizationId, "CREATED", null, null));
    public Task<CaptureInfo> CaptureAsync(string authorizationId, string requestId, decimal amount, string currency, CancellationToken ct)
    {
        Calls.Add("capture:" + authorizationId);
        if (CaptureRefusesFirst) { CaptureRefusesFirst = false; throw new PaymentException(422, "payment_refused", "authorization expired", issue: "AUTHORIZATION_EXPIRED"); }
        return Task.FromResult(new CaptureInfo("CAP1", "COMPLETED", amount, 1.1m, amount - 1.1m));
    }
    public Task<CaptureInfo?> FindCaptureAsync(string payPalOrderId, decimal amount, CancellationToken ct) => Task.FromResult<CaptureInfo?>(null);
    public Task<CaptureInfo> GetCaptureAsync(string captureId, CancellationToken ct) => Task.FromResult(new CaptureInfo(captureId, "COMPLETED", null, 1.1m, 5m));
    public Task<AuthInfo> ReauthorizeAsync(string authorizationId, string requestId, decimal amount, string currency, CancellationToken ct)
    {
        Calls.Add("reauth:" + authorizationId);
        if (ReauthRefuses) throw new PaymentException(422, "payment_refused", "cannot reauthorize", issue: "REAUTHORIZATION_NOT_ALLOWED");
        return Task.FromResult(new AuthInfo("AUTH2", "CREATED", new DateTimeOffset(2026, 2, 28, 0, 0, 0, TimeSpan.Zero), amount));
    }
    public Task<AuthInfo> VoidAsync(string authorizationId, string requestId, CancellationToken ct) { Calls.Add("void"); return Task.FromResult(new AuthInfo(authorizationId, "VOIDED", null, null)); }
    public Task<RefundInfo> RefundAsync(string captureId, string requestId, decimal amount, string currency, string invoiceNote, CancellationToken ct)
    {
        Calls.Add("refund:" + amount); LastRefund = amount;
        return Task.FromResult(new RefundInfo("REF" + Calls.Count, "COMPLETED", amount));
    }
    public Task<VaultedCard> SaveCardAsync(string merchantCustomerId, CardInput card, CancellationToken ct) => throw new NotSupportedException();
    public Task<VaultedCard?> GetVaultedCardAsync(string vaultId, CancellationToken ct) => throw new NotSupportedException();
    public Task DeleteVaultedCardAsync(string vaultId, CancellationToken ct) => throw new NotSupportedException();
    public Task<TxnSearchPage> SearchTransactionsAsync(DateTimeOffset from, DateTimeOffset to, int page, CancellationToken ct)
    {
        // two pages per window
        var lines = page == 1 ? Lines.Take(1).ToList() : Lines.Skip(1).ToList();
        Calls.Add($"search:{from:yyyyMMdd}:{page}");
        return Task.FromResult(new TxnSearchPage(lines, 2, Lines.Count, from));
    }
}

[TestClass]
public class OrderPaymentServiceTests
{
    private static (CatalogContext db, OrderPaymentService svc, FakeGateway gw, FakeClock clock) Build()
    {
        var db = new CatalogContext(new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var gw = new FakeGateway();
        var clock = new FakeClock();
        var settings = Options.Create(new PayPalSettings { ClientId = "x", ClientSecret = "x", Environment = "sandbox", Currency = "USD" });
        var cards = new SavedCardService(db, gw, new KeyedLocks(), NullLogger<SavedCardService>.Instance);
        var svc = new OrderPaymentService(db, gw, cards, new KeyedLocks(), settings, clock, NullLogger<OrderPaymentService>.Instance);
        return (db, svc, gw, clock);
    }

    private static async Task<Order> NewOrder(CatalogContext db, decimal price = 19.99m, int units = 3)
    {
        var order = new Order("buyer@x", new Address("s", "c", "st", "co", "z"),
            new List<OrderItem> { new(new CatalogItemOrdered(1, "p", "http://x/p.png"), price, units) });
        db.Orders.Add(order);
        await db.SaveChangesAsync();
        return order;
    }

    private static PayRequestInput Card() => new(CardValidator.Normalise("4111111111111111", "2030-12", "123", "n", null, null, null, null, null), null);

    [TestMethod]
    public async Task PayAuthorizesTotalToTheCentAndRepeatDoesNotAuthorizeTwice()
    {
        var (db, svc, gw, _) = Build();
        var order = await NewOrder(db); // 19.99 * 3 = 59.97
        await svc.PayAsync("buyer@x", order.Id, Card(), default);
        await svc.PayAsync("buyer@x", order.Id, Card(), default);
        CollectionAssert.AreEqual(new[] { "authorize:59.97" }, gw.Calls);
        Assert.AreEqual(OrderStatus.Authorized, (await db.Orders.FindAsync(order.Id))!.Status);
    }

    [TestMethod]
    public async Task OtherShopperCannotPayOrRefundAnOrder()
    {
        var (db, svc, _, _) = Build();
        var order = await NewOrder(db);
        var ex = await Assert.ThrowsExceptionAsync<PaymentException>(() => svc.PayAsync("someone@else", order.Id, Card(), default));
        Assert.AreEqual(404, ex.StatusCode);
        ex = await Assert.ThrowsExceptionAsync<PaymentException>(() => svc.RefundAsync("someone@else", order.Id, null, "k", default));
        Assert.AreEqual(404, ex.StatusCode);
    }

    [TestMethod]
    public async Task StaleAuthorizationIsRenewedBeforeCapture()
    {
        var (db, svc, gw, clock) = Build();
        var order = await NewOrder(db);
        await svc.PayAsync("buyer@x", order.Id, Card(), default);
        clock.Now = clock.Now.AddDays(5);
        var p = await svc.FulfilAsync(order.Id, default);
        CollectionAssert.AreEqual(new[] { "authorize:59.97", "reauth:AUTH1", "capture:AUTH2" }, gw.Calls);
        Assert.AreEqual("CAP1", p.CaptureId);
        Assert.AreEqual(1.1m, p.PayPalFee);
    }

    [TestMethod]
    public async Task UnrenewableAuthorizationSaysSoInOperatorTerms()
    {
        var (db, svc, gw, clock) = Build();
        var order = await NewOrder(db);
        await svc.PayAsync("buyer@x", order.Id, Card(), default);
        clock.Now = clock.Now.AddDays(31);
        var ex = await Assert.ThrowsExceptionAsync<PaymentException>(() => svc.FulfilAsync(order.Id, default));
        Assert.AreEqual("authorization_not_renewable", ex.Code);
        StringAssert.Contains(ex.Message, "cannot be renewed");
        Assert.IsFalse(gw.Calls.Any(c => c.StartsWith("capture")));
    }

    [TestMethod]
    public async Task RefundsNeverExceedCaptureAndRepeatKeyDoesNotRefundTwice()
    {
        var (db, svc, gw, _) = Build();
        var order = await NewOrder(db, 50m, 1);
        await svc.PayAsync("buyer@x", order.Id, Card(), default);
        await svc.FulfilAsync(order.Id, default);
        var r1 = await svc.RefundAsync("buyer@x", order.Id, 20m, "a", default);
        var r1b = await svc.RefundAsync("buyer@x", order.Id, 20m, "a", default);
        Assert.AreEqual(r1.PayPalRefundId, r1b.PayPalRefundId);
        await svc.RefundAsync("buyer@x", order.Id, 20m, "b", default); // distinct partial refund is legitimate
        var ex = await Assert.ThrowsExceptionAsync<PaymentException>(() => svc.RefundAsync("buyer@x", order.Id, 20m, "c", default));
        Assert.AreEqual(422, ex.StatusCode);
        await svc.RefundAsync("buyer@x", order.Id, null, "d", default);
        Assert.AreEqual(3, gw.Calls.Count(c => c.StartsWith("refund")));
        Assert.AreEqual(OrderStatus.Refunded, (await db.Orders.FindAsync(order.Id))!.Status);
    }

    [TestMethod]
    public async Task CancelVoidsBeforeFulfilmentAndIsRefusedAfter()
    {
        var (db, svc, gw, _) = Build();
        var order = await NewOrder(db);
        await svc.PayAsync("buyer@x", order.Id, Card(), default);
        await svc.CancelAsync(order.Id, default);
        await svc.CancelAsync(order.Id, default);
        Assert.AreEqual(1, gw.Calls.Count(c => c == "void"));
        var o2 = await NewOrder(db);
        await svc.PayAsync("buyer@x", o2.Id, Card(), default);
        await svc.FulfilAsync(o2.Id, default);
        var ex = await Assert.ThrowsExceptionAsync<PaymentException>(() => svc.CancelAsync(o2.Id, default));
        Assert.AreEqual(409, ex.StatusCode);
    }

    [TestMethod]
    public async Task ReconciliationCoversEveryWindowAndPageAndFlagsBothSides()
    {
        var (db, svc, gw, clock) = Build();
        var order = await NewOrder(db, 10m, 1);
        await svc.PayAsync("buyer@x", order.Id, Card(), default);
        await svc.FulfilAsync(order.Id, default); // capture id CAP1, captured at clock.Now (2026-01-01)
        gw.Lines.Add(new TxnLine("CAP1", "AUTH2", "T", "T0006", "S", 10m, "USD", -1m, clock.Now));
        gw.Lines.Add(new TxnLine("UNKNOWN9", null, null, "T0006", "S", 5m, "USD", null, clock.Now));
        gw.Calls.Clear();

        var rec = new ReconciliationService(gw, db);
        var report = await rec.ReportAsync(clock.Now.AddDays(-1), clock.Now.AddDays(70), default);
        Assert.AreEqual(3, report.Windows);                  // 71 days -> three <=30-day windows
        Assert.AreEqual(6, gw.Calls.Count(c => c.StartsWith("search"))); // 2 pages in each window
        Assert.IsTrue(report.Complete);
        Assert.AreEqual(1, report.Matched);
        Assert.AreEqual(1, report.PayPalOnly);
        Assert.AreEqual(0, report.EShopOnly.Count);

        // PayPal doesn't know the eShop capture -> eShop-only
        gw.Lines.Clear();
        var report2 = await rec.ReportAsync(clock.Now.AddDays(-1), clock.Now.AddDays(1), default);
        Assert.AreEqual(1, report2.EShopOnly.Count(e => e.Kind == "capture"));
    }

    [TestMethod]
    public void MoneyIsFormattedToTheCent()
    {
        Assert.AreEqual("59.97", MoneyFormat.ToWire(59.97m, "USD"));
        Assert.AreEqual("12.00", MoneyFormat.ToWire(12m, "USD"));
        Assert.AreEqual("1200", MoneyFormat.ToWire(1200m, "JPY"));
    }
}

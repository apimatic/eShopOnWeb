using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.Payments;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Payments;

[TestClass]
public class PaymentServiceTests
{
    private sealed class FakeClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FakeGateway : IPayPalGateway
    {
        public DateTimeOffset AuthCreated;
        public readonly List<string> Calls = new();
        public bool RenewalRefused;

        public Task<string> CreateOrderAsync(string requestId, string referenceId, string invoiceId, string amount, string currency, CancellationToken ct) => throw new NotImplementedException();
        public Task<AuthInfo> AuthorizeAsync(string paypalOrderId, string requestId, CardInput? card, string? vaultId, CancellationToken ct) => throw new NotImplementedException();
        public Task<AuthInfo?> FindAuthorizationAsync(string paypalOrderId, CancellationToken ct) => Task.FromResult<AuthInfo?>(null);
        public Task<AuthInfo> GetAuthorizationAsync(string authorizationId, CancellationToken ct) =>
            Task.FromResult(new AuthInfo(authorizationId, "CREATED", 20m, AuthCreated, AuthCreated.AddDays(29)));
        public Task<AuthInfo> ReauthorizeAsync(string authorizationId, string requestId, string amount, string currency, CancellationToken ct)
        {
            Calls.Add("reauthorize");
            if (RenewalRefused) throw new PaymentException(422, "refused", "REAUTHORIZATION_NOT_ALLOWED", fromProvider: true);
            return Task.FromResult(new AuthInfo("AUTH-2", "CREATED", 20m, DateTimeOffset.UtcNow, null));
        }
        public Task<CaptureInfo> CaptureAsync(string authorizationId, string requestId, CancellationToken ct)
        {
            Calls.Add("capture:" + authorizationId);
            return Task.FromResult(new CaptureInfo("CAP-1", "COMPLETED", 20m, 1.0m, 19.0m));
        }
        public Task<CaptureInfo?> FindCaptureAsync(string paypalOrderId, CancellationToken ct) => Task.FromResult<CaptureInfo?>(null);
        public Task<CaptureInfo> GetCaptureAsync(string captureId, CancellationToken ct) => throw new NotImplementedException();
        public Task<AuthInfo> VoidAsync(string authorizationId, string requestId, CancellationToken ct) => throw new NotImplementedException();
        public Task<RefundInfo> RefundAsync(string captureId, string requestId, string invoiceId, string amount, string currency, CancellationToken ct)
        {
            Calls.Add("refund:" + amount);
            return Task.FromResult(new RefundInfo("RF-" + Calls.Count, "COMPLETED", decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture)));
        }
        public Task<RefundInfo?> FindRefundAsync(string paypalOrderId, string invoiceId, CancellationToken ct) => Task.FromResult<RefundInfo?>(null);
        public Task<VaultedCard> VaultCardAsync(string customerId, string requestId, CardInput card, CancellationToken ct) => throw new NotImplementedException();
        public Task DeleteVaultedCardAsync(string vaultId, CancellationToken ct) => throw new NotImplementedException();
        public Task<TransactionPage> SearchTransactionsAsync(DateTimeOffset start, DateTimeOffset end, int page, CancellationToken ct) => throw new NotImplementedException();
    }

    private static (PaymentService svc, FakeGateway gw, CatalogContext db, FakeClock clock) Setup(int authAgeDays, bool captured = false)
    {
        var db = new CatalogContext(new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var clock = new FakeClock();
        var gw = new FakeGateway { AuthCreated = clock.Now.AddDays(-authAgeDays) };
        var item = new OrderItem(new CatalogItemOrdered(1, "Thing", "pic"), 20m, 1);
        var order = new Order("shopper", new Address("s", "c", "st", "co", "z"), new List<OrderItem> { item });
        order.SetStatus(captured ? OrderStatus.Fulfilled : OrderStatus.Authorized);
        db.Orders.Add(order);
        db.SaveChanges();
        db.Payments.Add(new Payment
        {
            OrderId = order.Id, BuyerId = "shopper", Currency = "USD", Amount = 20m, PayPalOrderId = "PP-ORDER",
            AuthorizationId = "AUTH-1", AuthorizationStatus = "CREATED", AuthorizedAt = gw.AuthCreated,
            CaptureId = captured ? "CAP-1" : null, CapturedAmount = captured ? 20m : null
        });
        db.SaveChanges();
        var settings = new PayPalSettings { ClientId = "x", ClientSecret = "y", Currency = "USD", Environment = "sandbox" };
        return (new PaymentService(db, gw, new Converge(), settings, clock, NullLogger<PaymentService>.Instance), gw, db, clock);
    }

    [TestMethod]
    public async Task Fulfil_fresh_authorization_captures_without_renewing()
    {
        var (svc, gw, _, _) = Setup(authAgeDays: 1);
        var view = await svc.FulfilAsync(1, default);
        CollectionAssert.AreEqual(new[] { "capture:AUTH-1" }, gw.Calls);
        Assert.AreEqual("Fulfilled", view.Status);
        Assert.AreEqual(1.0m, view.Payment!.Capture.PayPalFee);
        Assert.AreEqual(19.0m, view.Payment.Capture.NetAmount);
    }

    [TestMethod]
    public async Task Fulfil_stale_authorization_is_renewed_then_captured()
    {
        var (svc, gw, _, _) = Setup(authAgeDays: 10);
        var view = await svc.FulfilAsync(1, default);
        CollectionAssert.AreEqual(new[] { "reauthorize", "capture:AUTH-2" }, gw.Calls);
        Assert.AreEqual(1, view.Payment!.Authorization.Reauthorizations);
    }

    [TestMethod]
    public async Task Fulfil_authorization_too_old_to_renew_says_so_and_captures_nothing()
    {
        var (svc, gw, _, _) = Setup(authAgeDays: 30);
        var ex = await Assert.ThrowsExceptionAsync<PaymentException>(() => svc.FulfilAsync(1, default));
        Assert.AreEqual("AUTHORIZATION_EXPIRED", ex.Code);
        StringAssert.Contains(ex.Message, "cancel this order");
        Assert.AreEqual(0, gw.Calls.Count);
    }

    [TestMethod]
    public async Task Fulfil_renewal_refused_gives_operator_message()
    {
        var (svc, gw, _, _) = Setup(authAgeDays: 10);
        gw.RenewalRefused = true;
        var ex = await Assert.ThrowsExceptionAsync<PaymentException>(() => svc.FulfilAsync(1, default));
        Assert.AreEqual("AUTHORIZATION_EXPIRED", ex.Code);
        Assert.IsFalse(gw.Calls.Exists(c => c.StartsWith("capture")));
    }

    [TestMethod]
    public async Task Refund_same_key_twice_refunds_once_and_distinct_keys_stack()
    {
        var (svc, gw, _, _) = Setup(authAgeDays: 1, captured: true);
        var a = await svc.RefundAsync("shopper", 1, new RefundPayload("k1", 5m), default);
        var b = await svc.RefundAsync("shopper", 1, new RefundPayload("k1", 5m), default);
        var c = await svc.RefundAsync("shopper", 1, new RefundPayload("k2", 7m), default);
        Assert.AreEqual(a.RefundId, b.RefundId);
        Assert.AreNotEqual(a.RefundId, c.RefundId);
        CollectionAssert.AreEqual(new[] { "refund:5.00", "refund:7.00" }, gw.Calls);
        Assert.AreEqual(8m, c.RemainingRefundable);
    }

    [TestMethod]
    public async Task Refund_beyond_captured_amount_is_rejected_before_paypal()
    {
        var (svc, gw, _, _) = Setup(authAgeDays: 1, captured: true);
        await svc.RefundAsync("shopper", 1, new RefundPayload("k1", 15m), default);
        var ex = await Assert.ThrowsExceptionAsync<PaymentException>(() => svc.RefundAsync("shopper", 1, new RefundPayload("k2", 6m), default));
        Assert.AreEqual("REFUND_EXCEEDS_CAPTURE", ex.Code);
        Assert.AreEqual(1, gw.Calls.Count);
    }

    [TestMethod]
    public async Task Another_shoppers_order_is_not_found()
    {
        var (svc, _, _, _) = Setup(authAgeDays: 1, captured: true);
        var ex = await Assert.ThrowsExceptionAsync<PaymentException>(() => svc.RefundAsync("someone-else", 1, new RefundPayload("k1", 1m), default));
        Assert.AreEqual(404, ex.HttpStatus);
    }
}

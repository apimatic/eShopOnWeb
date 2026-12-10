using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.Payments;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

/// <summary>Payment flow rules against a fake PayPal gateway (no network).</summary>
[TestClass]
public class PaymentServiceTests
{
    private sealed class FakeUri : IUriComposer
    {
        public string ComposePicUri(string uriTemplate) => uriTemplate;
    }

    private sealed class FakeGateway : IPayPalGateway
    {
        public int Authorizations, Captures, Refunds, Voids, Reauths;
        public DateTimeOffset Expiry = DateTimeOffset.UtcNow.AddDays(20);
        public bool ReauthFails;
        public int FailCaptureConnections, FailRefundConnections, FailAuthorizeConnections;
        public readonly List<string> RefundRequestIds = new();
        public string? LastAuthorizeVaultId;

        public Task<VaultedCard> VaultCardAsync(CardInput card, string c, string r, CancellationToken ct) => Task.FromResult(new VaultedCard("vault-1", "VISA", "1111", "2030-12", false));
        public Task DeleteVaultedCardAsync(string vaultId, CancellationToken ct) => Task.CompletedTask;
        public Task<string> CreateOrderAsync(decimal amount, string currency, string customId, string requestId, CancellationToken ct) => Task.FromResult("PP-ORDER");

        public Task<AuthorizationInfo> AuthorizeOrderAsync(string id, CardInput? card, string? vaultId, string requestId, CancellationToken ct)
        {
            if (FailAuthorizeConnections > 0) { FailAuthorizeConnections--; throw new PayPalConnectionException("down", new Exception()); }
            Authorizations++;
            LastAuthorizeVaultId = vaultId;
            return Task.FromResult(new AuthorizationInfo("AUTH-1", "CREATED", AmountHeld, "USD", Expiry, false, "VISA", "1111"));
        }

        public decimal AmountHeld;
        public Task<AuthorizationInfo?> FindAuthorizationAsync(string id, CancellationToken ct) => Task.FromResult<AuthorizationInfo?>(null);
        public Task<AuthorizationInfo> GetAuthorizationAsync(string id, CancellationToken ct) => Task.FromResult(new AuthorizationInfo(id, "CREATED", AmountHeld, "USD", Expiry));

        public Task<AuthorizationInfo> ReauthorizeAsync(string id, decimal amount, string currency, string requestId, CancellationToken ct)
        {
            Reauths++;
            if (ReauthFails)
            {
                throw new PayPalException(422, "cannot reauthorize", "REAUTH", "dbg-1");
            }

            return Task.FromResult(new AuthorizationInfo(id, "CREATED", amount, currency, DateTimeOffset.UtcNow.AddDays(29)));
        }

        public Task<AuthorizationInfo> VoidAsync(string id, string requestId, CancellationToken ct)
        {
            Voids++;
            return Task.FromResult(new AuthorizationInfo(id, "VOIDED", null, null, null));
        }

        public Task<CaptureInfo> CaptureAsync(string id, decimal amount, string currency, string requestId, CancellationToken ct)
        {
            if (FailCaptureConnections > 0) { FailCaptureConnections--; throw new PayPalConnectionException("down", new Exception()); }
            Captures++;
            return Task.FromResult(new CaptureInfo("CAP-1", "COMPLETED", amount, 1.5m, amount - 1.5m, currency));
        }

        public Task<CaptureInfo> GetCaptureAsync(string id, CancellationToken ct) => throw new NotSupportedException();

        public Task<RefundInfo> RefundAsync(string captureId, decimal amount, string currency, string requestId, string customId, CancellationToken ct)
        {
            if (FailRefundConnections > 0) { FailRefundConnections--; throw new PayPalConnectionException("down", new Exception()); }
            Refunds++;
            RefundRequestIds.Add(requestId);
            return Task.FromResult(new RefundInfo("REF-" + Refunds, "COMPLETED", amount));
        }

        public Task<TransactionPage> SearchTransactionsAsync(DateTimeOffset from, DateTimeOffset to, int page, int pageSize, CancellationToken ct) =>
            Task.FromResult(new TransactionPage([], 1, 1));
    }

    private static readonly PayPalOptions Options = new() { ClientId = "x", ClientSecret = "x", Environment = "sandbox", Currency = "USD" };
    private static readonly CardInput Card = new() { Number = "4111111111111111", Expiry = "2030-12", SecurityCode = "123", Name = "T" };

    private static (CatalogContext Db, FakeGateway Gw, Func<CatalogContext, OrderPaymentService> Svc, int OrderId) Arrange()
    {
        var options = new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var db = new CatalogContext(options);
        db.CatalogItems.Add(new CatalogItem(1, 1, "d", "Item", 10.10m, "p.png"));
        db.SaveChanges();
        var gw = new FakeGateway();
        OrderPaymentService Svc(CatalogContext c) =>
            new(c, gw, new PaymentMethodService(c, gw, NullLogger<PaymentMethodService>.Instance), Options, NullLogger<OrderPaymentService>.Instance);
        var placement = new OrderPlacementService(db, new FakeUri(), Options);
        var order = placement.PlaceAsync("alice", [new OrderLineInput { CatalogItemId = 1, Quantity = 3 }], null, default).GetAwaiter().GetResult();
        gw.AmountHeld = order.Total();
        return (db, gw, Svc, order.Id);
    }

    [TestMethod]
    public async Task Pay_Twice_AuthorizesOnce_AndHoldsExactTotal()
    {
        var (db, gw, svc, id) = Arrange();
        var first = await svc(db).PayAsync("alice", id, null, Card, default);
        var second = await svc(db).PayAsync("alice", id, null, Card, default);
        Assert.AreEqual("Authorized", first.Payment.Status);
        Assert.AreEqual(30.30m, first.Payment.Amount);
        Assert.AreEqual("Authorized", second.Payment.Status);
        Assert.AreEqual(1, gw.Authorizations);
    }

    [TestMethod]
    public async Task Concurrent_Pay_AuthorizesOnce()
    {
        var (db, gw, svc, id) = Arrange();
        // separate contexts over the same store, like separate requests
        var opts = new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase("shared-" + Guid.NewGuid()).Options;
        using var seed = new CatalogContext(opts);
        seed.CatalogItems.Add(new CatalogItem(1, 1, "d", "Item", 10m, "p.png"));
        seed.SaveChanges();
        var order = await new OrderPlacementService(seed, new FakeUri(), Options).PlaceAsync("alice", [new OrderLineInput { CatalogItemId = 1, Quantity = 1 }], null, default);
        gw.AmountHeld = 10m;
        var tasks = Enumerable.Range(0, 6).Select(_ => Task.Run(async () =>
        {
            using var c = new CatalogContext(opts);
            try { await svc(c).PayAsync("alice", order.Id, null, Card, default); } catch (PaymentException) { }
        }));
        await Task.WhenAll(tasks);
        Assert.AreEqual(1, gw.Authorizations);
    }

    [TestMethod]
    public async Task Order_IsPrivateToItsBuyer()
    {
        var (db, _, svc, id) = Arrange();
        var ex = await Assert.ThrowsExceptionAsync<PaymentException>(() => svc(db).PayAsync("mallory", id, null, Card, default));
        Assert.AreEqual(404, ex.StatusCode);
        Assert.AreEqual(0, (await svc(db).MyOrdersAsync("mallory", default)).Count);
    }

    [TestMethod]
    public async Task Cancel_VoidsHold_AndNoCapture()
    {
        var (db, gw, svc, id) = Arrange();
        await svc(db).PayAsync("alice", id, null, Card, default);
        var view = await svc(db).CancelAsync(id, default);
        Assert.AreEqual("Cancelled", view.Payment.Status);
        Assert.AreEqual(1, gw.Voids);
        Assert.AreEqual(0, gw.Captures);
    }

    [TestMethod]
    public async Task Fulfil_Captures_StoresFeeAndNet_AndCancelIsThenRefused()
    {
        var (db, gw, svc, id) = Arrange();
        await svc(db).PayAsync("alice", id, null, Card, default);
        var view = await svc(db).FulfilAsync(id, default);
        await svc(db).FulfilAsync(id, default);
        Assert.AreEqual("Captured", view.Payment.Status);
        Assert.AreEqual(1.5m, view.Payment.PayPalFee);
        Assert.AreEqual(28.8m, view.Payment.NetAmount);
        Assert.AreEqual(1, gw.Captures);
        await Assert.ThrowsExceptionAsync<PaymentException>(() => svc(db).CancelAsync(id, default));
    }

    [TestMethod]
    public async Task Fulfil_RenewsExpiredAuthorization()
    {
        var (db, gw, svc, id) = Arrange();
        await svc(db).PayAsync("alice", id, null, Card, default);
        gw.Expiry = DateTimeOffset.UtcNow.AddDays(-1);
        var view = await svc(db).FulfilAsync(id, default);
        Assert.AreEqual(1, gw.Reauths);
        Assert.AreEqual("Captured", view.Payment.Status);
    }

    [TestMethod]
    public async Task Fulfil_UnrenewableExpiredAuthorization_ExplainsItself_AndCanBeCancelled()
    {
        var (db, gw, svc, id) = Arrange();
        await svc(db).PayAsync("alice", id, null, Card, default);
        gw.Expiry = DateTimeOffset.UtcNow.AddDays(-1);
        gw.ReauthFails = true;
        var ex = await Assert.ThrowsExceptionAsync<PaymentException>(() => svc(db).FulfilAsync(id, default));
        Assert.AreEqual("authorization_expired", ex.Code);
        StringAssert.Contains(ex.Message, "dbg-1");
        Assert.AreEqual(0, gw.Captures);
        Assert.AreEqual("Authorized", (await svc(db).MyOrdersAsync("alice", default)).Single().Payment.Status);
    }

    [TestMethod]
    public async Task Refunds_SameKeyOnce_DistinctPartialsAllowed_NeverBeyondCaptured()
    {
        var (db, gw, svc, id) = Arrange();
        await svc(db).PayAsync("alice", id, null, Card, default);
        await svc(db).FulfilAsync(id, default);

        var r1 = await svc(db).RefundAsync("alice", id, 10m, "k1", default);
        var r1Again = await svc(db).RefundAsync("alice", id, 10m, "k1", default);
        var r2 = await svc(db).RefundAsync("alice", id, 10m, "k2", default);
        Assert.AreEqual(r1.RefundId, r1Again.RefundId);
        Assert.AreNotEqual(r1.RefundId, r2.RefundId);
        Assert.AreEqual(2, gw.Refunds);

        var ex = await Assert.ThrowsExceptionAsync<PaymentException>(() => svc(db).RefundAsync("alice", id, 10.31m, "k3", default));
        Assert.AreEqual(400, ex.StatusCode);
        var last = await svc(db).RefundAsync("alice", id, null, "k4", default); // the rest
        Assert.AreEqual("Refunded", last.View.Payment.Status);
        Assert.AreEqual(30.30m, last.View.Payment.RefundedAmount);
        await Assert.ThrowsExceptionAsync<PaymentException>(() => svc(db).RefundAsync("alice", id, 0.01m, "k5", default));
    }

    [TestMethod]
    public async Task Refund_ByAnotherShopper_IsNotFound()
    {
        var (db, _, svc, id) = Arrange();
        await svc(db).PayAsync("alice", id, null, Card, default);
        await svc(db).FulfilAsync(id, default);
        var ex = await Assert.ThrowsExceptionAsync<PaymentException>(() => svc(db).RefundAsync("mallory", id, 1m, "k", default));
        Assert.AreEqual(404, ex.StatusCode);
    }

    [TestMethod]
    public async Task SavedCard_IsPerUser_AndGoneAfterDelete()
    {
        var (db, gw, svc, id) = Arrange();
        var methods = new PaymentMethodService(db, gw, NullLogger<PaymentMethodService>.Instance);
        var saved = await methods.SaveAsync("alice", Card, "key", default);
        var again = await methods.SaveAsync("alice", Card, "key", default);
        Assert.AreEqual(saved.Id, again.Id);
        Assert.AreEqual(0, (await methods.ListAsync("mallory", default)).Count);
        await Assert.ThrowsExceptionAsync<PaymentException>(() => methods.DeleteAsync("mallory", saved.Id, default));

        await svc(db).PayAsync("alice", id, saved.Id, null, default);
        Assert.AreEqual("vault-1", gw.LastAuthorizeVaultId);

        await methods.DeleteAsync("alice", saved.Id, default);
        Assert.AreEqual(0, (await methods.ListAsync("alice", default)).Count);
    }

    [TestMethod]
    public void Options_FailFast_OnMissingSetting_AndNameTheKey()
    {
        var ex = Assert.ThrowsException<InvalidOperationException>(() => new PayPalOptions { ClientId = "a", ClientSecret = " ", Environment = "sandbox", Currency = "USD" }.Validate());
        StringAssert.Contains(ex.Message, "PayPal:ClientSecret");
        new PayPalOptions { ClientId = "a", ClientSecret = "b", Environment = "sandbox", Currency = "USD", BaseUrl = "http://localhost:1234" }.Validate();
    }

    [TestMethod]
    public void Money_IsExactToTheCent()
    {
        Assert.AreEqual("30.30", PayPalMoney.Format(30.3m, "USD"));
        Assert.AreEqual("100", PayPalMoney.Format(100m, "JPY"));
        Assert.ThrowsException<ArgumentException>(() => PayPalMoney.Format(10.005m, "USD"));
    }

    [TestMethod]
    public async Task Capture_ConnectionFailure_IsReplayedOnce_ThenSettledByRepeatingFulfil()
    {
        var (db, gw, svc, id) = Arrange();
        await svc(db).PayAsync("alice", id, null, Card, default);
        gw.FailCaptureConnections = 1; // first attempt dies, the replay succeeds
        Assert.AreEqual("Captured", (await svc(db).FulfilAsync(id, default)).Payment.Status);

        var (db2, gw2, svc2, id2) = Arrange();
        await svc2(db2).PayAsync("alice", id2, null, Card, default);
        gw2.FailCaptureConnections = 2; // both die: outcome unknown, state stays Capturing
        await Assert.ThrowsExceptionAsync<PaymentException>(() => svc2(db2).FulfilAsync(id2, default));
        Assert.AreEqual("Capturing", (await svc2(db2).MyOrdersAsync("alice", default)).Single().Payment.Status);
        Assert.AreEqual("Captured", (await svc2(db2).FulfilAsync(id2, default)).Payment.Status);
        Assert.AreEqual(1, gw2.Captures);
    }

    [TestMethod]
    public async Task Authorize_ConnectionFailure_IsUnknown_AndSettledByRepeatingPay()
    {
        var (db, gw, svc, id) = Arrange();
        gw.FailAuthorizeConnections = 2;
        await Assert.ThrowsExceptionAsync<PaymentException>(() => svc(db).PayAsync("alice", id, null, Card, default));
        Assert.AreEqual("Unknown", (await svc(db).MyOrdersAsync("alice", default)).Single().Payment.Status);
        Assert.AreEqual("Authorized", (await svc(db).PayAsync("alice", id, null, Card, default)).Payment.Status);
        Assert.AreEqual(1, gw.Authorizations);
    }

    [TestMethod]
    public async Task Refund_ConnectionFailure_IsSettledByRepeatingSameKey()
    {
        var (db, gw, svc, id) = Arrange();
        await svc(db).PayAsync("alice", id, null, Card, default);
        await svc(db).FulfilAsync(id, default);
        gw.FailRefundConnections = 2;
        await Assert.ThrowsExceptionAsync<PaymentException>(() => svc(db).RefundAsync("alice", id, 5m, "k", default));
        var r = await svc(db).RefundAsync("alice", id, 5m, "k", default);
        Assert.IsNotNull(r.RefundId);
        Assert.AreEqual(1, gw.Refunds);
    }
}

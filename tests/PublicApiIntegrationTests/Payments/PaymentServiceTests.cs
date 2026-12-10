using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.Payments;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Microsoft.eShopWeb.PublicApiIntegrationTests.Payments;

/// <summary>Drives the payment lifecycle against a fake PayPal gateway and the in-memory database (no network).</summary>
[TestClass]
public class PaymentServiceTests
{
    private const string Shopper = "shopper@example.com";
    private const string Other = "other@example.com";

    private sealed class FakeUriComposer : IUriComposer
    {
        public string ComposePicUri(string uriTemplate) => uriTemplate;
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2030, 1, 1, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FakeGateway : IPayPalGateway
    {
        public int Authorizations, Captures, Reauths, Voids, Refunds;
        public List<string> CaptureAuthIds = new();
        public bool RejectReauth, RejectCapture;
        public TaskCompletionSource<bool>? HoldAuthorize;
        public decimal? AuthorizedAmount;
        public Func<DateTimeOffset?> AuthCreatedAt = () => null;

        public Task<string> CreateOrderAsync(string requestId, string invoiceId, string customId, decimal total, CancellationToken ct) => Task.FromResult("PPORDER" + customId);

        public async Task<AuthorizeResult> AuthorizeAsync(string requestId, string payPalOrderId, CardInput? card, string? vaultId, CancellationToken ct)
        {
            Interlocked.Increment(ref Authorizations);
            if (HoldAuthorize is not null) await HoldAuthorize.Task;
            return new AuthorizeResult("COMPLETED", false, "AUTH1", "CREATED", AuthCreatedAt(), null, AuthorizedAmount, "VISA", "1111");
        }

        public Task<AuthorizationInfo> GetAuthorizationAsync(string authorizationId, CancellationToken ct) =>
            Task.FromResult(new AuthorizationInfo(authorizationId, "CREATED", null, null, null));

        public Task<AuthorizationInfo> ReauthorizeAsync(string requestId, string authorizationId, decimal amount, CancellationToken ct)
        {
            Reauths++;
            if (RejectReauth) throw new PayPalException("PayPal rejected reauthorize (HTTP 422): cannot renew", 422, false);
            return Task.FromResult(new AuthorizationInfo("AUTH2", "CREATED", null, null, amount));
        }

        public Task<CaptureInfo> CaptureAsync(string requestId, string authorizationId, decimal amount, CancellationToken ct)
        {
            Captures++;
            CaptureAuthIds.Add(authorizationId);
            if (RejectCapture) throw new PayPalException("PayPal rejected capture (HTTP 422): expired", 422, false);
            return Task.FromResult(new CaptureInfo("CAP1", "COMPLETED", amount, 1.72m, amount - 1.72m));
        }

        public Task<CaptureInfo> GetCaptureAsync(string captureId, CancellationToken ct) => Task.FromResult(new CaptureInfo(captureId, "COMPLETED", null, null, null));

        public Task<AuthorizationInfo> VoidAsync(string requestId, string authorizationId, CancellationToken ct)
        {
            Voids++;
            return Task.FromResult(new AuthorizationInfo(authorizationId, "VOIDED", null, null, null));
        }

        public Task<RefundInfo> RefundAsync(string requestId, string captureId, decimal amount, CancellationToken ct)
        {
            Interlocked.Increment(ref Refunds);
            return Task.FromResult(new RefundInfo("RF" + Refunds, "COMPLETED", amount));
        }

        public Task<OrderPaymentsSnapshot> GetOrderPaymentsAsync(string payPalOrderId, CancellationToken ct) =>
            Task.FromResult(new OrderPaymentsSnapshot([], [], []));

        public Task<VaultedCard> CreateVaultedCardAsync(string requestId, string? customerId, string merchantCustomerId, CardInput card, CancellationToken ct) =>
            Task.FromResult(new VaultedCard("TOKEN-" + card.Number![^4..], "CUST1", "VISA", card.Number![^4..], card.Expiry, null));

        public Task DeleteVaultedCardAsync(string tokenId, CancellationToken ct) => Task.CompletedTask;

        public Task<TransactionPage> SearchTransactionsPageAsync(DateTimeOffset start, DateTimeOffset end, int page, CancellationToken ct) =>
            Task.FromResult(new TransactionPage([], 1, null));
    }

    private static readonly PayPalSettings Settings = new() { ClientId = "x", ClientSecret = "y", Currency = "USD", Environment = "sandbox" };
    private static readonly CardInput Card = new() { Name = "T", Number = "4111111111111111", Expiry = "2030-12", SecurityCode = "123" };

    private static (string Db, FakeGateway Gateway, Clock Clock) NewWorld(Action<CatalogContext>? seed = null)
    {
        var db = Guid.NewGuid().ToString();
        using var ctx = Ctx(db);
        ctx.CatalogItems.Add(new CatalogItem(1, 1, "d", "Mug", 10.10m, "mug.png"));
        ctx.CatalogItems.Add(new CatalogItem(1, 1, "d", "Shirt", 19.99m, "shirt.png"));
        ctx.SaveChanges();
        return (db, new FakeGateway(), new Clock());
    }

    private static CatalogContext Ctx(string db) =>
        new(new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(db).Options);

    private static PaymentService Svc(string db, FakeGateway gw, Clock clock)
    {
        var ctx = Ctx(db);
        var cards = new SavedCardService(ctx, gw, NullLogger<SavedCardService>.Instance);
        return new PaymentService(ctx, gw, cards, Settings, new FakeUriComposer(), NullLogger<PaymentService>.Instance, clock);
    }

    private static PlaceOrderInput Basket(int qty = 3) => new()
    {
        ShipToAddress = new ShipToAddressInput { Street = "1 Main", City = "Redmond", State = "WA", Country = "US", ZipCode = "98052" },
        Items = [new PlaceOrderItem { CatalogItemId = 1, Quantity = qty }, new PlaceOrderItem { CatalogItemId = 2, Quantity = 1 }],
    };

    private static async Task<int> AuthorizedOrder(string db, FakeGateway gw, Clock clock)
    {
        var svc = Svc(db, gw, clock);
        var placed = await svc.PlaceOrderAsync(Shopper, Basket(), default);
        await Svc(db, gw, clock).PayAsync(Shopper, placed.OrderId, new PayInput { Card = Card }, default);
        return placed.OrderId;
    }

    [TestMethod]
    public async Task PlaceOrder_UsesCatalogPricesAndStartsAwaitingPayment()
    {
        var (db, gw, clock) = NewWorld();
        var placed = await Svc(db, gw, clock).PlaceOrderAsync(Shopper, Basket(), default);
        Assert.AreEqual(50.29m, placed.Total);   // 3 x 10.10 + 19.99
        Assert.AreEqual(PaymentStates.AwaitingPayment, placed.PaymentState);
    }

    [TestMethod]
    public async Task Pay_Twice_AuthorizesOnce()
    {
        var (db, gw, clock) = NewWorld();
        var id = await AuthorizedOrder(db, gw, clock);
        var again = await Svc(db, gw, clock).PayAsync(Shopper, id, new PayInput { Card = Card }, default);
        Assert.AreEqual(PaymentStates.Authorized, again.State);
        Assert.AreEqual(1, gw.Authorizations);
    }

    [TestMethod]
    public async Task Pay_ConcurrentCaller_IsRefusedWhileFirstIsInFlight()
    {
        var (db, gw, clock) = NewWorld();
        var id = (await Svc(db, gw, clock).PlaceOrderAsync(Shopper, Basket(), default)).OrderId;
        gw.HoldAuthorize = new TaskCompletionSource<bool>();
        var first = Svc(db, gw, clock).PayAsync(Shopper, id, new PayInput { Card = Card }, default);
        while (Volatile.Read(ref gw.Authorizations) == 0) await Task.Delay(10);

        var ex = await Assert.ThrowsExceptionAsync<PaymentException>(() => Svc(db, gw, clock).PayAsync(Shopper, id, new PayInput { Card = Card }, default));
        Assert.AreEqual(409, ex.Status);

        gw.HoldAuthorize.SetResult(true);
        await first;
        Assert.AreEqual(1, gw.Authorizations);
    }

    [TestMethod]
    public async Task Pay_AmountMustMatchTotalToTheCent()
    {
        var (db, gw, clock) = NewWorld();
        var id = (await Svc(db, gw, clock).PlaceOrderAsync(Shopper, Basket(), default)).OrderId;
        var ex = await Assert.ThrowsExceptionAsync<PaymentException>(() => Svc(db, gw, clock).PayAsync(Shopper, id, new PayInput { Card = Card, Amount = 50.28m }, default));
        Assert.AreEqual(422, ex.Status);
        Assert.AreEqual(0, gw.Authorizations);
    }

    [TestMethod]
    public async Task OtherShopper_CannotSeeOrActOnAnOrder()
    {
        var (db, gw, clock) = NewWorld();
        var id = await AuthorizedOrder(db, gw, clock);
        var ex = await Assert.ThrowsExceptionAsync<PaymentException>(() => Svc(db, gw, clock).PayAsync(Other, id, new PayInput { Card = Card }, default));
        Assert.AreEqual(404, ex.Status);
        Assert.AreEqual(0, (await Svc(db, gw, clock).MyOrdersAsync(Other, default)).Count);
    }

    [TestMethod]
    public async Task Fulfil_CapturesAndStoresFeeAndNet_ThenRepeatIsIdempotent()
    {
        var (db, gw, clock) = NewWorld();
        var id = await AuthorizedOrder(db, gw, clock);
        var view = await Svc(db, gw, clock).FulfilAsync(id, default);
        Assert.AreEqual(PaymentStates.Captured, view.State);
        Assert.AreEqual(1.72m, view.PayPalFee);
        Assert.AreEqual(50.29m - 1.72m, view.NetAmount);
        await Svc(db, gw, clock).FulfilAsync(id, default);
        Assert.AreEqual(1, gw.Captures);
    }

    [TestMethod]
    public async Task Fulfil_StaleAuthorization_IsRenewedThenCaptured()
    {
        var (db, gw, clock) = NewWorld();
        gw.AuthCreatedAt = () => clock.Now;
        var id = await AuthorizedOrder(db, gw, clock);
        clock.Now = clock.Now.AddDays(10);
        var view = await Svc(db, gw, clock).FulfilAsync(id, default);
        Assert.AreEqual(PaymentStates.Captured, view.State);
        Assert.AreEqual(1, gw.Reauths);
        Assert.AreEqual("AUTH2", gw.CaptureAuthIds.Single());
    }

    [TestMethod]
    public async Task Fulfil_StaleAndNotRenewable_SaysWhatTheOperatorMustDo()
    {
        var (db, gw, clock) = NewWorld();
        gw.AuthCreatedAt = () => clock.Now;
        var id = await AuthorizedOrder(db, gw, clock);
        clock.Now = clock.Now.AddDays(40);
        gw.RejectCapture = true;   // PayPal no longer accepts the expired authorization
        var ex = await Assert.ThrowsExceptionAsync<PaymentException>(() => Svc(db, gw, clock).FulfilAsync(id, default));
        Assert.AreEqual(409, ex.Status);
        StringAssert.Contains(ex.Message, "cancel");
        StringAssert.Contains(ex.Message, "AUTH1");
        Assert.AreEqual(PaymentStates.NeedsOperator, (await Svc(db, gw, clock).MyOrdersAsync(Shopper, default)).Single().Payment.State);
        // the operator can still release the hold
        var cancelled = await Svc(db, gw, clock).CancelAsync(id, default);
        Assert.AreEqual(PaymentStates.Cancelled, cancelled.State);
    }

    [TestMethod]
    public async Task Cancel_ReleasesTheHold_AndIsRefusedAfterFulfilment()
    {
        var (db, gw, clock) = NewWorld();
        var a = await AuthorizedOrder(db, gw, clock);
        await Svc(db, gw, clock).CancelAsync(a, default);
        Assert.AreEqual(1, gw.Voids);
        var b = await AuthorizedOrder(db, gw, clock);
        await Svc(db, gw, clock).FulfilAsync(b, default);
        var ex = await Assert.ThrowsExceptionAsync<PaymentException>(() => Svc(db, gw, clock).CancelAsync(b, default));
        Assert.AreEqual(409, ex.Status);
    }

    [TestMethod]
    public async Task Refund_SameKeyTwice_RefundsOnce_DistinctPartialsAreFine_NeverBeyondCapture()
    {
        var (db, gw, clock) = NewWorld();
        var id = await AuthorizedOrder(db, gw, clock);
        await Svc(db, gw, clock).FulfilAsync(id, default);

        var r1 = await Svc(db, gw, clock).RefundAsync(Shopper, id, new RefundInput { Amount = 10m, IdempotencyKey = "a" }, default);
        var r1b = await Svc(db, gw, clock).RefundAsync(Shopper, id, new RefundInput { Amount = 10m, IdempotencyKey = "a" }, default);
        Assert.AreEqual(r1.RefundId, r1b.RefundId);
        Assert.AreEqual(1, gw.Refunds);
        Assert.AreEqual(PaymentStates.PartiallyRefunded, r1.Payment.State);

        var r2 = await Svc(db, gw, clock).RefundAsync(Shopper, id, new RefundInput { Amount = 5m, IdempotencyKey = "b" }, default);
        Assert.AreNotEqual(r1.RefundId, r2.RefundId);

        var tooMuch = await Assert.ThrowsExceptionAsync<PaymentException>(() => Svc(db, gw, clock).RefundAsync(Shopper, id, new RefundInput { Amount = 36m, IdempotencyKey = "c" }, default));
        Assert.AreEqual(422, tooMuch.Status);

        var rest = await Svc(db, gw, clock).RefundAsync(Shopper, id, new RefundInput { IdempotencyKey = "d" }, default);
        Assert.AreEqual(35.29m, rest.Amount);
        Assert.AreEqual(PaymentStates.Refunded, rest.Payment.State);
        Assert.AreEqual(3, gw.Refunds);
    }

    [TestMethod]
    public async Task SavedCards_AreOwnedByTheirShopper()
    {
        var (db, gw, clock) = NewWorld();
        var cards = new SavedCardService(Ctx(db), gw, NullLogger<SavedCardService>.Instance);
        var saved = await cards.SaveAsync(Shopper, Card, default);
        Assert.AreEqual("Visa ending 1111, expires 2030-12", saved.Description);

        Assert.AreEqual(0, (await new SavedCardService(Ctx(db), gw, NullLogger<SavedCardService>.Instance).ListAsync(Other, default)).PaymentMethods.Count);
        var del = await Assert.ThrowsExceptionAsync<PaymentException>(() => new SavedCardService(Ctx(db), gw, NullLogger<SavedCardService>.Instance).DeleteAsync(Other, saved.PaymentMethodId, default));
        Assert.AreEqual(404, del.Status);

        var id = (await Svc(db, gw, clock).PlaceOrderAsync(Other, Basket(), default)).OrderId;
        var use = await Assert.ThrowsExceptionAsync<PaymentException>(() => Svc(db, gw, clock).PayAsync(Other, id, new PayInput { PaymentMethodId = saved.PaymentMethodId }, default));
        Assert.AreEqual(422, use.Status);

        await new SavedCardService(Ctx(db), gw, NullLogger<SavedCardService>.Instance).DeleteAsync(Shopper, saved.PaymentMethodId, default);
        Assert.AreEqual(0, (await new SavedCardService(Ctx(db), gw, NullLogger<SavedCardService>.Instance).ListAsync(Shopper, default)).PaymentMethods.Count);
    }

    [TestMethod]
    public void CardValidation_NeverEchoesCardValues()
    {
        var ex = Assert.ThrowsException<PaymentException>(() => CardValidator.Normalize(new CardInput { Name = "T", Number = "4111111111111111", Expiry = "bad", SecurityCode = "123" }));
        Assert.IsFalse(ex.Message.Contains("4111"));
    }
}

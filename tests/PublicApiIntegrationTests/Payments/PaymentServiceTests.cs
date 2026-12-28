using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.Payments;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;
using Order = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Order;
using Address = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Address;
using OrderStatus = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.OrderStatus;

namespace Microsoft.eShopWeb.PublicApiIntegrationTests.Payments;

[TestClass]
public class PaymentServiceTests
{
    private sealed class FakeClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FakeGateway : PayPalGateway
    {
        public FakeGateway() : base(null!, new PayPalSettings { Currency = "USD" }, NullLogger<PayPalGateway>.Instance) { }

        public List<string> Calls { get; } = new();
        public bool ReauthorizeFails { get; set; }
        public int Refunds { get; private set; }

        public override Task<PaymentAuthorization> GetAuthorizationAsync(string authorizationId) =>
            Task.FromResult(new PaymentAuthorization { Id = authorizationId, Status = AuthorizationStatus.Created });

        public override Task<PaymentAuthorization> ReauthorizeAsync(string authorizationId, string requestId, decimal amount)
        {
            Calls.Add("reauthorize");
            if (ReauthorizeFails)
                throw new PaymentException(422, "unprocessable_entity", "PayPal rejected the request (REAUTHORIZATION_NOT_ALLOWED).");
            return Task.FromResult(new PaymentAuthorization { Id = "AUTH-2", Status = AuthorizationStatus.Created, CreateTime = "2026-06-01T12:00:00Z" });
        }

        public override Task<CapturedPayment> CaptureAsync(string authorizationId, string requestId, decimal amount)
        {
            Calls.Add("capture:" + authorizationId);
            return Task.FromResult(new CapturedPayment
            {
                Id = "CAP-1", Status = CaptureStatus.Completed, Amount = new Money { CurrencyCode = "USD", Value = PayPalGateway.FormatAmount(amount) },
                SellerReceivableBreakdown = new SellerReceivableBreakdown
                {
                    GrossAmount = new Money { CurrencyCode = "USD", Value = PayPalGateway.FormatAmount(amount) },
                    PaypalFee = new Money { CurrencyCode = "USD", Value = "1.72" },
                    NetAmount = new Money { CurrencyCode = "USD", Value = PayPalGateway.FormatAmount(amount - 1.72m) },
                },
            });
        }

        public override Task<Refund> RefundAsync(string captureId, string requestId, decimal amount, string customId)
        {
            Refunds++;
            return Task.FromResult(new Refund { Id = "RF-" + Refunds, Status = RefundStatus.Completed });
        }
    }

    private static (OrderPaymentService Service, CatalogContext Db, FakeGateway Gateway, FakeClock Clock) Build(string name)
    {
        var db = new CatalogContext(new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(name).Options);
        var gateway = new FakeGateway();
        var clock = new FakeClock();
        return (new OrderPaymentService(db, gateway, new KeyedLock(), clock, NullLogger<OrderPaymentService>.Instance), db, gateway, clock);
    }

    private static async Task<int> SeedAuthorizedAsync(CatalogContext db, DateTimeOffset authorizedAt)
    {
        var item = new CatalogItemOrdered(1, "Mug", "mug.png");
        var order = new Order("buyer", new Address("s", "c", "st", "co", "z"), new List<OrderItem> { new(item, 10m, 2) });
        db.Orders.Add(order);
        await db.SaveChangesAsync();
        order.AttachPayment(new Payment
        {
            OrderId = order.Id, Reference = "eshop-test", Currency = "USD", Amount = 20m, AuthorizationId = "AUTH-1",
            AuthorizationStatus = "CREATED", AuthorizationCreatedAt = authorizedAt, PayPalOrderId = "PP-1",
        });
        order.SetStatus(OrderStatus.Authorized);
        await db.SaveChangesAsync();
        return order.Id;
    }

    [TestMethod]
    public async Task StaleAuthorizationIsRenewedThenCaptured()
    {
        var (service, db, gateway, clock) = Build(nameof(StaleAuthorizationIsRenewedThenCaptured));
        var id = await SeedAuthorizedAsync(db, clock.Now.AddDays(-5));

        var view = await service.FulfilAsync(id);

        CollectionAssert.AreEqual(new[] { "reauthorize", "capture:AUTH-2" }, gateway.Calls);
        Assert.AreEqual("Fulfilled", view.Status);
        Assert.AreEqual(20m, view.Payment!.CapturedAmount);
        Assert.AreEqual(1.72m, view.Payment.PayPalFee);
        Assert.AreEqual(18.28m, view.Payment.NetAmount);
        Assert.AreEqual(1, view.Payment.ReauthorizationCount);
    }

    [TestMethod]
    public async Task FreshAuthorizationIsCapturedWithoutReauthorizing()
    {
        var (service, db, gateway, clock) = Build(nameof(FreshAuthorizationIsCapturedWithoutReauthorizing));
        var id = await SeedAuthorizedAsync(db, clock.Now.AddDays(-1));
        await service.FulfilAsync(id);
        await service.FulfilAsync(id);   // repeat: no second capture
        CollectionAssert.AreEqual(new[] { "capture:AUTH-1" }, gateway.Calls);
    }

    [TestMethod]
    public async Task UnrenewableAuthorizationSaysSoAndDoesNotCapture()
    {
        var (service, db, gateway, clock) = Build(nameof(UnrenewableAuthorizationSaysSoAndDoesNotCapture));
        gateway.ReauthorizeFails = true;
        var id = await SeedAuthorizedAsync(db, clock.Now.AddDays(-5));

        var ex = await Assert.ThrowsExceptionAsync<PaymentException>(() => service.FulfilAsync(id));

        Assert.AreEqual(409, ex.StatusCode);
        Assert.AreEqual("authorization_not_renewable", ex.Code);
        StringAssert.Contains(ex.Message, "ask the shopper to pay again");
        CollectionAssert.AreEqual(new[] { "reauthorize" }, gateway.Calls);
    }

    [TestMethod]
    public async Task AuthorizationOlderThan29DaysIsNotRenewed()
    {
        var (service, db, gateway, clock) = Build(nameof(AuthorizationOlderThan29DaysIsNotRenewed));
        var id = await SeedAuthorizedAsync(db, clock.Now.AddDays(-40));

        var ex = await Assert.ThrowsExceptionAsync<PaymentException>(() => service.FulfilAsync(id));

        Assert.AreEqual("authorization_expired", ex.Code);
        Assert.AreEqual(0, gateway.Calls.Count);
    }

    [TestMethod]
    public async Task RefundsAreIdempotentPerKeyAndNeverExceedTheCapture()
    {
        var (service, db, gateway, clock) = Build(nameof(RefundsAreIdempotentPerKeyAndNeverExceedTheCapture));
        var id = await SeedAuthorizedAsync(db, clock.Now.AddDays(-1));
        await service.FulfilAsync(id);

        var first = await service.RefundAsync("buyer", id, 5m, "a");
        var again = await service.RefundAsync("buyer", id, 5m, "a");
        Assert.AreEqual(first.Refund.RefundId, again.Refund.RefundId);
        Assert.AreEqual(1, gateway.Refunds);

        var second = await service.RefundAsync("buyer", id, 5m, "b");   // a distinct partial refund is legitimate
        Assert.AreNotEqual(first.Refund.RefundId, second.Refund.RefundId);

        var over = await Assert.ThrowsExceptionAsync<PaymentException>(() => service.RefundAsync("buyer", id, 11m, "c"));
        Assert.AreEqual("refund_exceeds_captured", over.Code);

        var rest = await service.RefundAsync("buyer", id, null, "d");   // full remainder
        Assert.AreEqual(10m, rest.Refund.Amount);
        Assert.AreEqual("Refunded", rest.Order.Status);

        await Assert.ThrowsExceptionAsync<PaymentException>(() => service.RefundAsync("someone-else", id, 1m, "e"));
    }

    [TestMethod]
    public async Task KeyedLockSerialisesSameKey()
    {
        var locks = new KeyedLock();
        int running = 0, max = 0;
        await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            using (await locks.AcquireAsync("k"))
            {
                var now = System.Threading.Interlocked.Increment(ref running);
                max = Math.Max(max, now);
                await Task.Delay(10);
                System.Threading.Interlocked.Decrement(ref running);
            }
        }));
        Assert.AreEqual(1, max);
    }

    [TestMethod]
    public void SettingsRefuseMissingCredentials()
    {
        var s = new PayPalSettings { ClientId = "a", ClientSecret = " ", Environment = "sandbox", Currency = "USD" };
        var ex = Assert.ThrowsException<InvalidOperationException>(() => s.Validate());
        StringAssert.Contains(ex.Message, "PayPal:ClientSecret");
    }
}

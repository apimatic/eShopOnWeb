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
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;

namespace PublicApiIntegrationTests.Payments;

public class FakeClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>PayPal gateway stand-in that records calls; no network.</summary>
public class FakeGateway : PayPalGateway
{
    public FakeGateway() : base(null!, NullLogger<PayPalGateway>.Instance) { }

    public List<string> Calls { get; } = new();
    public string? AuthorizationExpires { get; set; }
    public bool RefuseReauthorize { get; set; }

    private static Money M(string v) => new() { CurrencyCode = "USD", Value = v };

    public override Task<PaymentAuthorization> GetAuthorization(string authorizationId, CancellationToken ct) =>
        Task.FromResult(new PaymentAuthorization
        {
            Id = authorizationId,
            Status = AuthorizationStatus.Created,
            ExpirationTime = AuthorizationExpires
        });

    public override Task<PaymentAuthorization> Reauthorize(string authorizationId, string requestId, string amount, string currency, CancellationToken ct)
    {
        Calls.Add("reauthorize");
        if (RefuseReauthorize)
            throw new ProviderFailure("reauthorize payment", 422, "UNPROCESSABLE_ENTITY", "refused", null, new[] { "AUTHORIZATION_ALREADY_EXPIRED" }, false);
        return Task.FromResult(new PaymentAuthorization { Id = authorizationId, Status = AuthorizationStatus.Created, ExpirationTime = "2026-07-30T00:00:00Z" });
    }

    public override Task<CapturedPayment> Capture(string authorizationId, string requestId, string amount, string currency, string invoiceId, CancellationToken ct)
    {
        Calls.Add($"capture:{amount}");
        return Task.FromResult(new CapturedPayment
        {
            Id = "CAP1",
            Status = CaptureStatus.Completed,
            Amount = M(amount),
            SellerReceivableBreakdown = new SellerReceivableBreakdown { GrossAmount = M(amount), PaypalFee = M("1.50"), NetAmount = M("8.50") }
        });
    }

    public override Task<PayPalServerSdk.Models.Refund> Refund(string captureId, string requestId, string amount, string currency, string customId, string? note, CancellationToken ct)
    {
        Calls.Add($"refund:{amount}:{requestId}");
        return Task.FromResult(new PayPalServerSdk.Models.Refund { Id = "REF" + Calls.Count, Status = RefundStatus.Completed });
    }

    public override Task Void(string authorizationId, string requestId, CancellationToken ct)
    {
        Calls.Add("void");
        return Task.CompletedTask;
    }
}

[TestClass]
public class PaymentServiceTests
{
    private CatalogContext _db = null!;
    private FakeGateway _gw = null!;
    private FakeClock _clock = null!;
    private PaymentService _svc = null!;

    [TestInitialize]
    public void Setup()
    {
        _db = new CatalogContext(new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        _gw = new FakeGateway();
        _clock = new FakeClock();
        var options = new PayPalOptions { ClientId = "x", ClientSecret = "y", Environment = "sandbox", Currency = "USD" };
        var cards = new SavedCardService(_db, _gw, options, new KeyedLock(), NullLogger<SavedCardService>.Instance);
        _svc = new PaymentService(_db, _gw, cards, options, new KeyedLock(), _clock, NullLogger<PaymentService>.Instance);
    }

    private async Task<Payment> SeedAuthorizedAsync(DateTimeOffset authorizedAt)
    {
        var order = new Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Order("shopper", new Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Address("s", "c", "st", "co", "z"),
            new List<OrderItem> { new(new CatalogItemOrdered(1, "n", "p"), 10m, 1) });
        var p = new Payment
        {
            Order = order, BuyerId = "shopper", Currency = "USD", Amount = 10m, State = PaymentState.Authorized,
            PayPalOrderId = "PO1", AuthorizationId = "AUTH1", AuthorizationStatus = "CREATED",
            AuthorizedAt = authorizedAt, AuthorizationCreatedAt = authorizedAt, AuthorizationExpiresAt = authorizedAt.AddDays(29)
        };
        _db.Payments.Add(p);
        await _db.SaveChangesAsync();
        return p;
    }

    [TestMethod]
    public async Task Fulfil_WithinHonorPeriod_CapturesWithoutReauthorizing()
    {
        var p = await SeedAuthorizedAsync(_clock.Now.AddDays(-1));
        _gw.AuthorizationExpires = _clock.Now.AddDays(28).ToString("O");
        var v = await _svc.FulfilAsync(p.OrderId, default);
        Assert.AreEqual("Captured", v.Payment.State);
        CollectionAssert.AreEqual(new[] { "capture:10.00" }, _gw.Calls);
        Assert.AreEqual(1.50m, v.Payment.PayPalFee);
        Assert.AreEqual(8.50m, v.Payment.NetAmount);
    }

    [TestMethod]
    public async Task Fulfil_StaleAuthorization_IsRenewedThenCaptured()
    {
        var p = await SeedAuthorizedAsync(_clock.Now.AddDays(-5));
        _gw.AuthorizationExpires = _clock.Now.AddDays(24).ToString("O");
        var v = await _svc.FulfilAsync(p.OrderId, default);
        Assert.AreEqual("Captured", v.Payment.State);
        CollectionAssert.AreEqual(new[] { "reauthorize", "capture:10.00" }, _gw.Calls);
    }

    [TestMethod]
    public async Task Fulfil_AuthorizationTooOld_SaysItCannotBeRenewed()
    {
        var p = await SeedAuthorizedAsync(_clock.Now.AddDays(-31));
        _gw.AuthorizationExpires = _clock.Now.AddDays(-1).ToString("O");
        var ex = await Assert.ThrowsExceptionAsync<PaymentException>(() => _svc.FulfilAsync(p.OrderId, default));
        Assert.AreEqual("AUTHORIZATION_NOT_RENEWABLE", ex.Code);
        Assert.AreEqual(System.Net.HttpStatusCode.Conflict, ex.Status);
        StringAssert.Contains(ex.Message, "cancel the order");
        Assert.AreEqual(0, _gw.Calls.Count, "nothing may be sent to PayPal");
    }

    [TestMethod]
    public async Task Fulfil_PayPalRefusesRenewal_IsReportedAsNotRenewable()
    {
        var p = await SeedAuthorizedAsync(_clock.Now.AddDays(-10));
        _gw.AuthorizationExpires = _clock.Now.AddDays(19).ToString("O");
        _gw.RefuseReauthorize = true;
        var ex = await Assert.ThrowsExceptionAsync<PaymentException>(() => _svc.FulfilAsync(p.OrderId, default));
        Assert.AreEqual("AUTHORIZATION_NOT_RENEWABLE", ex.Code);
    }

    [TestMethod]
    public async Task Refund_SameKeyRefundsOnce_DistinctKeysAddUp_NeverBeyondCaptured()
    {
        var p = await SeedAuthorizedAsync(_clock.Now);
        _gw.AuthorizationExpires = _clock.Now.AddDays(28).ToString("O");
        await _svc.FulfilAsync(p.OrderId, default);

        var a1 = await _svc.RefundAsync("shopper", p.OrderId, "k1", 4m, null, default);
        var a2 = await _svc.RefundAsync("shopper", p.OrderId, "k1", 4m, null, default);
        Assert.AreEqual(a1.Refund.RefundId, a2.Refund.RefundId);
        Assert.AreEqual(1, _gw.Calls.FindAll(c => c.StartsWith("refund:")).Count, "one PayPal refund for one key");

        await _svc.RefundAsync("shopper", p.OrderId, "k2", 4m, null, default);
        Assert.AreEqual(2, _gw.Calls.FindAll(c => c.StartsWith("refund:")).Count);

        var ex = await Assert.ThrowsExceptionAsync<PaymentException>(() => _svc.RefundAsync("shopper", p.OrderId, "k3", 3m, null, default));
        Assert.AreEqual("REFUND_EXCEEDS_CAPTURED", ex.Code);

        await Assert.ThrowsExceptionAsync<PaymentException>(() => _svc.RefundAsync("shopper", p.OrderId, "k1", 5m, null, default)); // key reuse, other amount

        var last = await _svc.RefundAsync("shopper", p.OrderId, "k4", null, null, default); // the remaining 2.00
        Assert.AreEqual(2m, last.Refund.Amount);
        Assert.AreEqual("Refunded", last.Order.Payment.State);
    }

    [TestMethod]
    public async Task AnotherShoppersOrder_LooksMissing()
    {
        var p = await SeedAuthorizedAsync(_clock.Now);
        var ex = await Assert.ThrowsExceptionAsync<PaymentException>(() => _svc.PayAsync("someone-else", p.OrderId, new PayInput(null, 1), default));
        Assert.AreEqual(System.Net.HttpStatusCode.NotFound, ex.Status);
        ex = await Assert.ThrowsExceptionAsync<PaymentException>(() => _svc.RefundAsync("someone-else", p.OrderId, "k", 1m, null, default));
        Assert.AreEqual(System.Net.HttpStatusCode.NotFound, ex.Status);
    }

    [TestMethod]
    public void Options_ValidationNamesTheKeyNeverTheValue()
    {
        var o = new PayPalOptions { ClientId = "", ClientSecret = "s3cret-value", Environment = "sandbox", Currency = "USD" };
        var problems = o.Validate();
        Assert.IsTrue(problems.Count == 1 && problems[0].Contains("PayPal:ClientId"));
        Assert.IsFalse(string.Join(" ", problems).Contains("s3cret-value"));
        Assert.AreEqual("47.50", new PayPalOptions { Currency = "USD" }.FormatAmount(47.5m));
    }
}

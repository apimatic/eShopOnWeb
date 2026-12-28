using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Payments;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.Payments;

/// <summary>Drives PaymentService against a scripted PayPal gateway and an in-memory database (no network, no real PayPal).</summary>
public class PaymentServiceTests
{
    private readonly CatalogContext _db;
    private readonly IPayPalGateway _paypal = Substitute.For<IPayPalGateway>();
    private readonly PaymentService _service;
    private int _refundSeq;

    public PaymentServiceTests()
    {
        var options = new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        _db = new CatalogContext(options);
        _db.CatalogItems.Add(new CatalogItem(1, 1, "desc", "Mug", 8.50m, "mug.png"));
        _db.CatalogItems.Add(new CatalogItem(1, 1, "desc", "Shirt", 19.50m, "shirt.png"));
        _db.SaveChanges();

        _paypal.CreateOrderAsync(default!, default!, default!, default!, default!, default).ReturnsForAnyArgs("PPORDER1");
        _paypal.AuthorizeAsync(default!, default!, default, default, default).ReturnsForAnyArgs(ci =>
            Task.FromResult(new AuthorizeResult(false, "COMPLETED", new AuthInfo("AUTH1", "CREATED", HeldAmount ?? 47.50m, "USD", DateTimeOffset.UtcNow, null), "VISA", "1111")));
        _paypal.GetAuthorizationAsync(default!, default).ReturnsForAnyArgs(ci => Task.FromResult(new AuthInfo("AUTH1", "CREATED", 47.50m, "USD", DateTimeOffset.UtcNow, null)));
        _paypal.CaptureAsync(default!, default!, default!, default!, default).ReturnsForAnyArgs(Task.FromResult(new CaptureInfo("CAP1", "COMPLETED", 47.50m, "USD", 1.72m, 45.78m)));
        _paypal.RefundAsync(default!, default!, default!, default!, default!, default).ReturnsForAnyArgs(ci =>
            Task.FromResult(new RefundInfo($"REF{++_refundSeq}", "COMPLETED", decimal.Parse(ci.ArgAt<string>(2), System.Globalization.CultureInfo.InvariantCulture), ci.ArgAt<string>(4))));

        var settings = new PayPalOptions { ClientId = "id", ClientSecret = "secret", Environment = "sandbox", Currency = "usd" };
        _service = new PaymentService(_db, _paypal, settings, new KeyedLocks(), NullLogger<PaymentService>.Instance);
    }

    private decimal? HeldAmount;

    private async Task<int> PaidOrder(string buyer = "alice")
    {
        var order = await _service.PlaceOrderAsync(buyer, new[] { new OrderLineInput(1, 1), new OrderLineInput(2, 2) }, null, default);
        await _service.PayAsync(buyer, order.OrderId, new CardInput("A", "4111111111111111", "2030-12", "123"), null, default);
        return order.OrderId;
    }

    [Fact]
    public async Task Order_total_comes_from_catalog_prices_and_starts_awaiting_payment()
    {
        var order = await _service.PlaceOrderAsync("alice", new[] { new OrderLineInput(1, 1), new OrderLineInput(2, 2) }, null, default);
        Assert.Equal(47.50m, order.Total);
        Assert.Equal("AwaitingPayment", order.Status);
    }

    [Fact]
    public async Task Pay_twice_authorizes_once()
    {
        var id = await PaidOrder();
        await _service.PayAsync("alice", id, new CardInput("A", "4111111111111111", "2030-12", "123"), null, default);
        await _paypal.ReceivedWithAnyArgs(1).AuthorizeAsync(default!, default!, default, default, default);
    }

    [Fact]
    public async Task Hold_that_differs_from_the_total_is_voided_and_not_recorded()
    {
        HeldAmount = 47.49m;
        var order = await _service.PlaceOrderAsync("alice", new[] { new OrderLineInput(1, 1), new OrderLineInput(2, 2) }, null, default);
        await Assert.ThrowsAsync<PaymentException>(() => _service.PayAsync("alice", order.OrderId, new CardInput("A", "4111111111111111", "2030-12", "123"), null, default));
        await _paypal.ReceivedWithAnyArgs(1).VoidAsync(default!, default!, default);
        Assert.Equal("AwaitingPayment", (await _service.GetMyOrdersAsync("alice", default)).Single().Status);
    }

    [Fact]
    public async Task Other_shoppers_cannot_see_or_act_on_an_order()
    {
        var id = await PaidOrder("alice");
        Assert.Empty(await _service.GetMyOrdersAsync("bob", default));
        var ex = await Assert.ThrowsAsync<PaymentException>(() => _service.PayAsync("bob", id, new CardInput("B", "4111111111111111", "2030-12", null), null, default));
        Assert.Equal(404, ex.StatusCode);
        ex = await Assert.ThrowsAsync<PaymentException>(() => _service.RefundAsync("bob", id, null, "k", default));
        Assert.Equal(404, ex.StatusCode);
    }

    [Fact]
    public async Task Fulfil_records_captured_amount_fee_and_net_as_reported()
    {
        var id = await PaidOrder();
        var fulfilled = await _service.FulfilAsync(id, default);
        Assert.Equal("Fulfilled", fulfilled.Status);
        Assert.Equal(47.50m, fulfilled.Payment!.CapturedAmount);
        Assert.Equal(1.72m, fulfilled.Payment.PayPalFee);
        Assert.Equal(45.78m, fulfilled.Payment.NetAmount);
    }

    [Fact]
    public async Task Refund_never_exceeds_captured_and_same_key_refunds_once()
    {
        var id = await PaidOrder();
        await _service.FulfilAsync(id, default);

        var first = await _service.RefundAsync("alice", id, 40m, "k1", default);
        var again = await _service.RefundAsync("alice", id, 40m, "k1", default);
        Assert.Equal(first.RefundId, again.RefundId);
        await _paypal.ReceivedWithAnyArgs(1).RefundAsync(default!, default!, default!, default!, default!, default);

        var ex = await Assert.ThrowsAsync<PaymentException>(() => _service.RefundAsync("alice", id, 10m, "k2", default));
        Assert.Equal(422, ex.StatusCode);

        var second = await _service.RefundAsync("alice", id, 7.50m, "k3", default); // a distinct partial refund is legitimate
        Assert.NotEqual(first.RefundId, second.RefundId);
        var order = (await _service.GetMyOrdersAsync("alice", default)).Single();
        Assert.Equal("Refunded", order.Status);
        Assert.Equal(0m, order.Payment!.RefundableAmount);
    }

    [Fact]
    public async Task Cancel_after_authorization_voids_and_cancel_after_fulfil_is_refused()
    {
        var id = await PaidOrder();
        var cancelled = await _service.CancelAsync(id, default);
        Assert.Equal("Cancelled", cancelled.Status);
        await _paypal.ReceivedWithAnyArgs(1).VoidAsync(default!, default!, default);

        var id2 = await PaidOrder();
        await _service.FulfilAsync(id2, default);
        await Assert.ThrowsAsync<PaymentException>(() => _service.CancelAsync(id2, default));
    }

    [Fact]
    public async Task Stale_authorization_is_renewed_before_capture()
    {
        var id = await PaidOrder();
        _paypal.GetAuthorizationAsync(default!, default).ReturnsForAnyArgs(Task.FromResult(new AuthInfo("AUTH1", "CREATED", 47.50m, "USD", DateTimeOffset.UtcNow.AddDays(-10), null)));
        _paypal.ReauthorizeAsync(default!, default!, default!, default!, default).ReturnsForAnyArgs(Task.FromResult(new AuthInfo("AUTH2", "CREATED", 47.50m, "USD", DateTimeOffset.UtcNow, null)));
        var order = await _service.FulfilAsync(id, default);
        Assert.Equal("Fulfilled", order.Status);
        Assert.Equal("AUTH2", order.Payment!.AuthorizationId);
    }

    [Fact]
    public async Task Expired_authorization_that_cannot_be_renewed_gives_an_operator_message()
    {
        var id = await PaidOrder();
        _paypal.GetAuthorizationAsync(default!, default).ReturnsForAnyArgs(Task.FromResult(new AuthInfo("AUTH1", "CREATED", 47.50m, "USD", DateTimeOffset.UtcNow.AddDays(-40), null)));
        _paypal.CaptureAsync(default!, default!, default!, default!, default).ReturnsForAnyArgs<Task<CaptureInfo>>(ci =>
            throw new PayPalFailure(PayPalFailureKind.Rejected, "CaptureAuthorizedPayment", 422, "AUTHORIZATION_EXPIRED", null, "dbg", new Exception()));
        var ex = await Assert.ThrowsAsync<PaymentException>(() => _service.FulfilAsync(id, default));
        Assert.Equal("authorization_not_renewable", ex.Code);
        Assert.Contains("cancel", ex.Message, StringComparison.OrdinalIgnoreCase);
    }
}

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Payments;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure;

public class PaymentServiceTests
{
    private sealed class FixedClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly IPayPalGateway _gw = Substitute.For<IPayPalGateway>();
    private readonly FixedClock _clock = new();
    private readonly CatalogContext _db;
    private readonly PaymentService _svc;

    private static readonly CardDetails Card = new() { Number = "4111111111111111", ExpiryMonth = 12, ExpiryYear = DateTime.UtcNow.Year + 2, SecurityCode = "123" };

    public PaymentServiceTests()
    {
        var options = new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        _db = new CatalogContext(options);
        _db.CatalogItems.Add(new CatalogItem(1, 1, "d", "Mug", 10.25m, "/img.png"));
        _db.SaveChanges();

        var uri = Substitute.For<IUriComposer>();
        uri.ComposePicUri(Arg.Any<string>()).Returns(ci => ci.Arg<string>());
        var settings = Options.Create(new PayPalSettings { ClientId = "x", ClientSecret = "y", Environment = "sandbox", Currency = "USD" });
        _svc = new PaymentService(_db, _gw, settings, uri, new PaymentLocks(), NullLogger<PaymentService>.Instance, _clock);

        _gw.CreateOrderAsync(default, default!, default!, default!).ReturnsForAnyArgs("PPORDER");
        _gw.AuthorizeOrderAsync(default!, default, default, default!).ReturnsForAnyArgs(ci =>
            new AuthorizeOutcome("COMPLETED", false, new PayPalAuthorization("AUTH1", "CREATED", 20.50m, _clock.Now, _clock.Now.AddDays(29)), "VISA", "1111"));
    }

    private async Task<int> PaidOrderAsync()
    {
        var order = await _svc.PlaceOrderAsync("shopper", new[] { new OrderLineInput(1, 2) }, null, default);
        await _svc.PayAsync("shopper", order.Id, new PayInput(Card, null), default);
        return order.Id;
    }

    [Fact]
    public async Task Paying_twice_authorizes_once_for_the_exact_total()
    {
        var id = await PaidOrderAsync();
        await _svc.PayAsync("shopper", id, new PayInput(Card, null), default);

        await _gw.Received(1).AuthorizeOrderAsync(Arg.Any<string>(), Arg.Any<CardDetails?>(), Arg.Any<string?>(), Arg.Any<string>());
        await _gw.Received(1).CreateOrderAsync(20.50m, "USD", Arg.Any<string>(), Arg.Any<string>());
    }

    [Fact]
    public async Task Another_shoppers_order_is_not_found()
    {
        var order = await _svc.PlaceOrderAsync("shopper", new[] { new OrderLineInput(1, 1) }, null, default);
        var ex = await Assert.ThrowsAsync<PaymentException>(() => _svc.PayAsync("someone-else", order.Id, new PayInput(Card, null), default));
        Assert.Equal(404, ex.StatusCode);
    }

    [Fact]
    public async Task Stale_authorization_is_renewed_before_capture()
    {
        var id = await PaidOrderAsync();
        _clock.Now = _clock.Now.AddDays(5);
        _gw.GetAuthorizationAsync("AUTH1").ReturnsForAnyArgs(new PayPalAuthorization("AUTH1", "CREATED", 20.50m, new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), null));
        _gw.ReauthorizeAsync(default!, default, default!, default!).ReturnsForAnyArgs(new PayPalAuthorization("AUTH2", "CREATED", 20.50m, _clock.Now, null));
        _gw.CaptureAsync(default!, default, default!, default!).ReturnsForAnyArgs(new PayPalCapture("CAP1", "COMPLETED", 20.50m, 1.00m, 19.50m, null));

        var result = await _svc.FulfilAsync(id, default);

        Assert.Equal(OrderStatus.Fulfilled, result.Order.Status);
        await _gw.Received(1).CaptureAsync("AUTH2", 20.50m, "USD", Arg.Any<string>(), Arg.Any<CancellationToken>());
        Assert.Equal(19.50m, result.Payment!.NetAmount);
        Assert.Equal(1.00m, result.Payment.PayPalFee);
    }

    [Fact]
    public async Task Authorization_past_its_renewal_window_gives_an_operator_actionable_error_and_captures_nothing()
    {
        var id = await PaidOrderAsync();
        _clock.Now = _clock.Now.AddDays(40);
        _gw.GetAuthorizationAsync("AUTH1").ReturnsForAnyArgs(new PayPalAuthorization("AUTH1", "CREATED", 20.50m, new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), null));

        var ex = await Assert.ThrowsAsync<PaymentException>(() => _svc.FulfilAsync(id, default));

        Assert.Equal(409, ex.StatusCode);
        Assert.Equal("authorization_expired", ex.Code);
        Assert.Contains("Action:", ex.Message);
        await _gw.DidNotReceiveWithAnyArgs().CaptureAsync(default!, default, default!, default!, default);
    }

    [Fact]
    public async Task Refunds_are_capped_at_the_captured_amount_and_idempotent_per_key()
    {
        var id = await PaidOrderAsync();
        _gw.GetAuthorizationAsync("AUTH1").ReturnsForAnyArgs(new PayPalAuthorization("AUTH1", "CREATED", 20.50m, _clock.Now, null));
        _gw.CaptureAsync(default!, default, default!, default!).ReturnsForAnyArgs(new PayPalCapture("CAP1", "COMPLETED", 20.50m, 1m, 19.5m, null));
        await _svc.FulfilAsync(id, default);
        _gw.RefundAsync(default!, default, default!, default!, default!).ReturnsForAnyArgs(ci => new PayPalRefundInfo("R" + Guid.NewGuid().ToString("N")[..6], "COMPLETED", ci.ArgAt<decimal>(1), null));

        var first = await _svc.RefundAsync("shopper", id, "key-1", 5m, default);
        var again = await _svc.RefundAsync("shopper", id, "key-1", 5m, default);
        Assert.Equal(first.Refund.PayPalRefundId, again.Refund.PayPalRefundId);
        await _gw.Received(1).RefundAsync("CAP1", 5m, "USD", Arg.Any<string>(), Arg.Any<string>());

        var tooMuch = await Assert.ThrowsAsync<PaymentException>(() => _svc.RefundAsync("shopper", id, "key-2", 15.51m, default));
        Assert.Equal("refund_exceeds_captured", tooMuch.Code);

        var rest = await _svc.RefundAsync("shopper", id, "key-3", null, default);
        Assert.Equal(15.50m, rest.Refund.Amount);
        Assert.Equal(OrderStatus.Refunded, rest.State.Order.Status);
    }

    [Fact]
    public async Task Cancel_before_fulfilment_voids_the_hold()
    {
        var id = await PaidOrderAsync();
        _gw.GetAuthorizationAsync("AUTH1").ReturnsForAnyArgs(new PayPalAuthorization("AUTH1", "CREATED", 20.50m, _clock.Now, null));

        var result = await _svc.CancelAsync(id, default);

        Assert.Equal(OrderStatus.Cancelled, result.Order.Status);
        await _gw.Received(1).VoidAsync("AUTH1", Arg.Any<string>());
        await _gw.DidNotReceiveWithAnyArgs().CaptureAsync(default!, default, default!, default!, default);
    }
}

using System.Threading;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.Payments;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.PublicApi;

public class PaymentServiceTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly Clock _clock = new();
    private readonly IPayPalGateway _paypal = Substitute.For<IPayPalGateway>();
    private readonly CatalogContext _db;
    private readonly PaymentService _service;

    private static readonly CardRequestModel Card = new() { Number = "4111 1111 1111 1111", Expiry = "12/30", SecurityCode = "123" };

    public PaymentServiceTests()
    {
        _db = new CatalogContext(new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        _db.CatalogItems.Add(new CatalogItem(1, 1, "Mug", "Mug", 10.10m, "x.png"));
        _db.SaveChanges();
        var uri = Substitute.For<IUriComposer>();
        uri.ComposePicUri(Arg.Any<string>()).Returns("http://x/x.png");
        var settings = Options.Create(new PayPalSettings { ClientId = "id", ClientSecret = "secret", Environment = "sandbox", Currency = "USD" });
        _service = new PaymentService(_db, _paypal, new Turns(), uri, settings, _clock, NullLogger<PaymentService>.Instance);
    }

    private async Task<int> PlaceOrder(int qty = 3) =>
        (await _service.CreateOrderAsync("alice", new[] { new OrderLineRequest { CatalogItemId = 1, Quantity = qty } }, null, default)).OrderId;

    private AuthInfo Auth(decimal amount = 30.30m, string status = "CREATED", int ageDays = 0) =>
        new("AUTH1", status, amount, "USD", _clock.Now.AddDays(-ageDays), _clock.Now.AddDays(29 - ageDays), null);

    private void AuthorizesWith(AuthInfo auth) =>
        _paypal.AuthorizeAsync(Arg.Any<AuthorizeCardRequest>(), Arg.Any<CancellationToken>())
            .Returns(new AuthorizeOutcome("PPORDER", "COMPLETED", auth, false));

    [Fact]
    public async Task Order_total_is_sent_to_the_cent_and_a_repeat_pay_authorizes_once()
    {
        var id = await PlaceOrder();
        AuthorizesWith(Auth());
        _paypal.GetAuthorizationAsync("AUTH1", Arg.Any<CancellationToken>()).Returns(Auth());

        await _service.PayAsync("alice", id, Card, null, default);
        var again = await _service.PayAsync("alice", id, Card, null, default);

        Assert.Equal("Authorized", again.Status);
        await _paypal.Received(1).AuthorizeAsync(Arg.Is<AuthorizeCardRequest>(r => r.Amount == 30.30m && r.Currency == "USD"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Another_shoppers_order_is_not_found()
    {
        var id = await PlaceOrder();
        var ex = await Assert.ThrowsAsync<PaymentApiException>(() => _service.PayAsync("mallory", id, Card, null, default));
        Assert.Equal(404, ex.StatusCode);
    }

    [Fact]
    public async Task A_hold_that_differs_from_the_total_is_voided_and_the_payment_refused()
    {
        var id = await PlaceOrder();
        AuthorizesWith(Auth(amount: 30.00m));
        _paypal.VoidAsync("AUTH1", Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Auth(status: "VOIDED"));

        await Assert.ThrowsAsync<PaymentApiException>(() => _service.PayAsync("alice", id, Card, null, default));
        await _paypal.Received(1).VoidAsync("AUTH1", Arg.Any<string>(), Arg.Any<CancellationToken>());
        Assert.Equal("AwaitingPayment", (await _service.MyOrdersAsync("alice", default))[0].Status);
    }

    private async Task<int> PaidAndFulfilled(int ageDays = 0)
    {
        var id = await PlaceOrder();
        AuthorizesWith(Auth());
        await _service.PayAsync("alice", id, Card, null, default);
        _clock.Now = _clock.Now.AddDays(ageDays);
        return id;
    }

    [Fact]
    public async Task Fulfil_reports_what_PayPal_reported()
    {
        var id = await PaidAndFulfilled();
        _paypal.GetAuthorizationAsync("AUTH1", Arg.Any<CancellationToken>()).Returns(Auth());
        _paypal.CaptureAsync("AUTH1", Arg.Any<string>(), 30.30m, "USD", Arg.Any<CancellationToken>()).Returns(new CaptureInfo("CAP1", "COMPLETED", 30.30m, 1.47m, 28.83m));

        var view = await _service.FulfilAsync(id, default);

        Assert.Equal(1.47m, view.Payment.PayPalFee);
        Assert.Equal(28.83m, view.Payment.NetAmount);
        Assert.Equal(30.30m, view.Payment.CapturedAmount);
    }

    [Fact]
    public async Task A_stale_authorization_is_renewed_before_capture()
    {
        var id = await PaidAndFulfilled(ageDays: 10);
        _paypal.GetAuthorizationAsync("AUTH1", Arg.Any<CancellationToken>()).Returns(Auth(ageDays: 10));
        _paypal.ReauthorizeAsync("AUTH1", Arg.Any<string>(), 30.30m, "USD", Arg.Any<CancellationToken>())
            .Returns(new AuthInfo("AUTH2", "CREATED", 30.30m, "USD", _clock.Now, _clock.Now.AddDays(29), null));
        _paypal.CaptureAsync("AUTH2", Arg.Any<string>(), 30.30m, "USD", Arg.Any<CancellationToken>()).Returns(new CaptureInfo("CAP1", "COMPLETED", 30.30m, 1m, 29.30m));

        var view = await _service.FulfilAsync(id, default);

        Assert.Equal("Fulfilled", view.Status);
        await _paypal.Received(1).ReauthorizeAsync("AUTH1", Arg.Any<string>(), Arg.Any<decimal>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_authorization_that_cannot_be_renewed_says_so_for_the_operator()
    {
        var id = await PaidAndFulfilled(ageDays: 40);
        _paypal.GetAuthorizationAsync("AUTH1", Arg.Any<CancellationToken>()).Returns(Auth(ageDays: 40));

        var ex = await Assert.ThrowsAsync<PaymentApiException>(() => _service.FulfilAsync(id, default));

        Assert.Equal(409, ex.StatusCode);
        Assert.Equal("authorization_expired", ex.Code);
        Assert.Contains("pay the order again", ex.Message);
        await _paypal.DidNotReceive().CaptureAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<decimal>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    private async Task<int> Captured()
    {
        var id = await PaidAndFulfilled();
        _paypal.GetAuthorizationAsync("AUTH1", Arg.Any<CancellationToken>()).Returns(Auth());
        _paypal.CaptureAsync("AUTH1", Arg.Any<string>(), 30.30m, "USD", Arg.Any<CancellationToken>()).Returns(new CaptureInfo("CAP1", "COMPLETED", 30.30m, 1m, 29.30m));
        await _service.FulfilAsync(id, default);
        return id;
    }

    [Fact]
    public async Task Refunds_never_exceed_the_capture_and_a_repeated_key_refunds_once()
    {
        var id = await Captured();
        _paypal.RefundAsync("CAP1", Arg.Any<string>(), Arg.Any<decimal>(), "USD", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci => new RefundInfo("R" + ci.ArgAt<decimal>(2), "COMPLETED", ci.ArgAt<decimal>(2)));

        _paypal.GetRefundAsync("R10.0", Arg.Any<CancellationToken>()).Returns(new RefundInfo("R10.0", "COMPLETED", 10m));
        _paypal.GetRefundAsync("R10", Arg.Any<CancellationToken>()).Returns(new RefundInfo("R10", "COMPLETED", 10m));
        var first = await _service.RefundAsync("alice", id, "k1", 10m, default);
        var repeat = await _service.RefundAsync("alice", id, "k1", 10m, default);
        await _service.RefundAsync("alice", id, "k2", 5m, default);

        Assert.Equal(first.RefundId, repeat.RefundId);
        await _paypal.Received(1).RefundAsync("CAP1", Arg.Any<string>(), 10m, "USD", Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _paypal.Received(1).RefundAsync("CAP1", Arg.Any<string>(), 5m, "USD", Arg.Any<string>(), Arg.Any<CancellationToken>());

        var over = await Assert.ThrowsAsync<PaymentApiException>(() => _service.RefundAsync("alice", id, "k3", 15.31m, default));
        Assert.Equal("refund_exceeds_capture", over.Code);
        var reused = await Assert.ThrowsAsync<PaymentApiException>(() => _service.RefundAsync("alice", id, "k1", 11m, default));
        Assert.Equal("idempotency_key_reused", reused.Code);

        var rest = await _service.RefundAsync("alice", id, "k4", null, default);   // full remaining
        Assert.Equal(15.30m, rest.Amount);
        Assert.Equal("Refunded", rest.Order.Status);
    }

    [Fact]
    public async Task Cancel_after_fulfilment_is_refused()
    {
        var id = await Captured();
        var ex = await Assert.ThrowsAsync<PaymentApiException>(() => _service.CancelAsync(id, default));
        Assert.Equal("already_fulfilled", ex.Code);
    }
}

public class PaymentSettingsAndMathTests
{
    [Fact]
    public void Missing_secret_refuses_to_start_without_echoing_values()
    {
        var s = new PayPalSettings { ClientId = "visible-id", ClientSecret = " ", Environment = "sandbox", Currency = "USD" };
        var ex = Assert.Throws<InvalidOperationException>(s.Validate);
        Assert.Contains("PayPal:ClientSecret", ex.Message);
        Assert.DoesNotContain("visible-id", ex.Message);
    }

    [Fact]
    public void A_non_sandbox_environment_needs_an_explicit_base_url()
    {
        var s = new PayPalSettings { ClientId = "a", ClientSecret = "b", Environment = "live", Currency = "usd" };
        Assert.Throws<InvalidOperationException>(s.Validate);
        s.BaseUrl = "https://api-m.paypal.com";
        s.Validate();
        Assert.Equal("USD", s.Currency);
    }

    [Theory]
    [InlineData("12/30", "2030-12")]
    [InlineData("2030-12", "2030-12")]
    [InlineData("1/2031", "2031-01")]
    [InlineData("13/30", null)]
    public void Expiry_is_normalised(string input, string? expected) => Assert.Equal(expected, PaymentMath.NormalizeExpiry(input));

    [Fact]
    public void Amounts_are_formatted_to_the_cent_in_the_invariant_culture()
    {
        Assert.Equal("30.30", PaymentMath.Format(30.3m));
        Assert.Equal("0.01", PaymentMath.Format(0.005m));
        Assert.Equal(0m, PaymentMath.RemainingRefundable(10m, 12m));
    }

    [Fact]
    public void Card_details_never_print()
    {
        var card = new CardDetails("n", "4111111111111111", "2030-12", "123", null);
        Assert.DoesNotContain("4111", card.ToString());
        Assert.DoesNotContain("4111", new CardRequestModel { Number = "4111111111111111" }.ToString());
    }
}

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.Payments;

public class OrderPaymentServiceTests
{
    private const string Shopper = "shopper@example.com";
    private readonly PaymentTestHost _host = new();

    private async Task<int> PlaceOrderAsync(string buyer = Shopper)
    {
        var order = await _host.OrderService().CreateOrderAsync(buyer, new[] { new OrderLine(1, 2), new OrderLine(2, 1) }, null, default);
        return order.Id;
    }

    private void GatewayAuthorizes(string authId = "AUTH-1", decimal amount = 44.99m, DateTimeOffset? createdAt = null)
    {
        _host.Gateway.AuthorizeAsync(Arg.Any<GatewayAuthorizeRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GatewayAuthorizeResult("PPORDER-1", "COMPLETED", GatewayAuthorizationOutcome.Authorized,
                new GatewayAuthorization(authId, "CREATED", amount, "USD", createdAt ?? _host.Time.Now, (createdAt ?? _host.Time.Now).AddDays(29)),
                "VISA", "1111", null));
    }

    private void GatewayCaptures(decimal amount = 44.99m) =>
        _host.Gateway.CaptureAsync(Arg.Any<string>(), Arg.Any<decimal>(), "USD", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci => new GatewayCapture("CAP-" + ci.ArgAt<string>(0), "COMPLETED", amount, "USD", 1.60m, amount - 1.60m, _host.Time.Now));

    [Fact]
    public async Task CreateOrder_PricesFromCatalog_AndStartsAwaitingPayment()
    {
        var order = await _host.OrderService().CreateOrderAsync(Shopper, new[] { new OrderLine(1, 2), new OrderLine(2, 1) }, null, default);

        Assert.Equal(OrderStatus.AwaitingPayment, order.Status);
        Assert.Equal(2 * 12.50m + 19.99m, order.Total());
    }

    [Fact]
    public async Task CreateOrder_RejectsUnknownCatalogItem()
    {
        await Assert.ThrowsAsync<PaymentValidationException>(() =>
            _host.OrderService().CreateOrderAsync(Shopper, new[] { new OrderLine(999, 1) }, null, default));
    }

    [Fact]
    public async Task Pay_AuthorizesExactOrderTotal_AndASecondPayDoesNotAuthorizeAgain()
    {
        var orderId = await PlaceOrderAsync();
        GatewayAuthorizes();

        var first = await _host.OrderService().PayAsync(Shopper, orderId, PaymentTestHost.TestCard, null, default);
        var second = await _host.OrderService().PayAsync(Shopper, orderId, PaymentTestHost.TestCard, null, default);

        Assert.Equal(PaymentActionOutcome.Succeeded, first.Outcome);
        Assert.Equal(PaymentStatus.Authorized, first.Order.Payment!.Status);
        Assert.Equal(OrderStatus.PaymentAuthorized, first.Order.Status);
        Assert.Equal(PaymentActionOutcome.AlreadyDone, second.Outcome);
        await _host.Gateway.Received(1).AuthorizeAsync(Arg.Is<GatewayAuthorizeRequest>(r => r.Amount == 44.99m && r.Currency == "USD"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Pay_ConcurrentDoubleClick_IsRefusedByTheClaim()
    {
        var orderId = await PlaceOrderAsync();
        var release = new TaskCompletionSource();
        _host.Gateway.AuthorizeAsync(Arg.Any<GatewayAuthorizeRequest>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                await release.Task;
                return new GatewayAuthorizeResult("PPORDER-1", "COMPLETED", GatewayAuthorizationOutcome.Authorized,
                    new GatewayAuthorization("AUTH-1", "CREATED", 44.99m, "USD", _host.Time.Now, null), "VISA", "1111", null);
            });

        var first = _host.OrderService().PayAsync(Shopper, orderId, PaymentTestHost.TestCard, null, default);
        await Task.Delay(100);
        await Assert.ThrowsAsync<PaymentConflictException>(() => _host.OrderService().PayAsync(Shopper, orderId, PaymentTestHost.TestCard, null, default));
        release.SetResult();
        Assert.Equal(PaymentActionOutcome.Succeeded, (await first).Outcome);
        await _host.Gateway.Received(1).AuthorizeAsync(Arg.Any<GatewayAuthorizeRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Pay_SomeoneElsesOrder_IsNotFound()
    {
        var orderId = await PlaceOrderAsync("other@example.com");
        await Assert.ThrowsAsync<PaymentNotFoundException>(() => _host.OrderService().PayAsync(Shopper, orderId, PaymentTestHost.TestCard, null, default));
    }

    [Fact]
    public async Task Pay_Declined_AllowsANewAttemptWithNewRequestIds()
    {
        var orderId = await PlaceOrderAsync();
        _host.Gateway.AuthorizeAsync(Arg.Any<GatewayAuthorizeRequest>(), Arg.Any<CancellationToken>())
            .Returns(
                _ => throw new PaymentGatewayException(PaymentGatewayErrorKind.Rejected, "Card declined", 422, "UNPROCESSABLE_ENTITY", "dbg-1"),
                _ => new GatewayAuthorizeResult("PPORDER-2", "COMPLETED", GatewayAuthorizationOutcome.Authorized,
                    new GatewayAuthorization("AUTH-2", "CREATED", 44.99m, "USD", _host.Time.Now, null), "VISA", "1111", null));

        var declined = await _host.OrderService().PayAsync(Shopper, orderId, PaymentTestHost.TestCard, null, default);
        var retried = await _host.OrderService().PayAsync(Shopper, orderId, PaymentTestHost.TestCard, null, default);

        Assert.Equal(PaymentActionOutcome.Declined, declined.Outcome);
        Assert.Contains("dbg-1", declined.Order.Payment!.PayPalDebugId);
        Assert.Equal(PaymentActionOutcome.Succeeded, retried.Outcome);
        var prefixes = _host.Gateway.ReceivedCalls().Select(c => ((GatewayAuthorizeRequest)c.GetArguments()[0]!).RequestIdPrefix).ToList();
        Assert.Equal(2, prefixes.Distinct().Count());
    }

    [Fact]
    public async Task Pay_UnknownOutcome_IsRecorded_AndTheNextPayReplaysTheSameAttempt()
    {
        var orderId = await PlaceOrderAsync();
        _host.Gateway.AuthorizeAsync(Arg.Any<GatewayAuthorizeRequest>(), Arg.Any<CancellationToken>())
            .Returns(
                _ => throw new PaymentOutcomeUnknownException("connection dropped", knownPayPalOrderId: "PPORDER-9"),
                _ => new GatewayAuthorizeResult("PPORDER-9", "COMPLETED", GatewayAuthorizationOutcome.Authorized,
                    new GatewayAuthorization("AUTH-9", "CREATED", 44.99m, "USD", _host.Time.Now, null), "VISA", "1111", null));

        var unknown = await _host.OrderService().PayAsync(Shopper, orderId, PaymentTestHost.TestCard, null, default);
        Assert.Equal(PaymentActionOutcome.OutcomeUnknown, unknown.Outcome);
        Assert.Equal(UnsettledPaymentOperation.Authorize, unknown.Order.Payment!.UnsettledOperation);

        var settled = await _host.OrderService().PayAsync(Shopper, orderId, PaymentTestHost.TestCard, null, default);
        Assert.Equal(PaymentActionOutcome.Succeeded, settled.Outcome);
        Assert.Equal(1, settled.Order.Payment!.AttemptCount);

        var calls = _host.Gateway.ReceivedCalls().Select(c => (GatewayAuthorizeRequest)c.GetArguments()[0]!).ToList();
        Assert.Equal(calls[0].RequestIdPrefix, calls[1].RequestIdPrefix);
        Assert.Equal("PPORDER-9", calls[1].ExistingPayPalOrderId);
    }

    [Fact]
    public async Task Fulfil_CapturesAndRecordsFeeAndNet()
    {
        var orderId = await PlaceOrderAsync();
        GatewayAuthorizes();
        GatewayCaptures();
        await _host.OrderService().PayAsync(Shopper, orderId, PaymentTestHost.TestCard, null, default);

        var result = await _host.OrderService().FulfilAsync(orderId, default);
        var again = await _host.OrderService().FulfilAsync(orderId, default);

        var payment = result.Order.Payment!;
        Assert.Equal(OrderStatus.Fulfilled, result.Order.Status);
        Assert.Equal(44.99m, payment.CapturedAmount);
        Assert.Equal(1.60m, payment.PayPalFee);
        Assert.Equal(43.39m, payment.NetAmount);
        Assert.Equal(PaymentActionOutcome.AlreadyDone, again.Outcome);
        await _host.Gateway.Received(1).CaptureAsync("AUTH-1", 44.99m, "USD", Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _host.Gateway.DidNotReceiveWithAnyArgs().ReauthorizeAsync(default!, default, default!, default!, default);
    }

    [Fact]
    public async Task Fulfil_StaleAuthorization_IsRenewedBeforeCapture()
    {
        var orderId = await PlaceOrderAsync();
        GatewayAuthorizes();
        GatewayCaptures();
        await _host.OrderService().PayAsync(Shopper, orderId, PaymentTestHost.TestCard, null, default);
        _host.Gateway.ReauthorizeAsync("AUTH-1", 44.99m, "USD", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new GatewayAuthorization("AUTH-RENEWED", "CREATED", 44.99m, "USD", _host.Time.Now.AddDays(5), _host.Time.Now.AddDays(29)));

        _host.Time.Now = _host.Time.Now.AddDays(5); // past PayPal's 3-day honour period
        var result = await _host.OrderService().FulfilAsync(orderId, default);

        Assert.Equal(PaymentActionOutcome.Succeeded, result.Outcome);
        Assert.Equal("AUTH-RENEWED", result.Order.Payment!.AuthorizationId);
        Assert.Equal("AUTH-1", result.Order.Payment.OriginalAuthorizationId);
        Assert.Equal(1, result.Order.Payment.ReauthorizationCount);
        await _host.Gateway.Received(1).CaptureAsync("AUTH-RENEWED", 44.99m, "USD", Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Fulfil_ExpiredAuthorization_FailsWithOperatorGuidance_AndOrderCanBePaidAgain()
    {
        var orderId = await PlaceOrderAsync();
        GatewayAuthorizes();
        await _host.OrderService().PayAsync(Shopper, orderId, PaymentTestHost.TestCard, null, default);

        _host.Time.Now = _host.Time.Now.AddDays(31); // past the authorization's expiry
        var ex = await Assert.ThrowsAsync<AuthorizationNotRenewableException>(() => _host.OrderService().FulfilAsync(orderId, default));

        Assert.Contains("can no longer be captured or renewed", ex.Message);
        Assert.Contains($"/api/orders/{orderId}/pay", ex.Message);
        Assert.Contains("No money was taken", ex.Message);
        var orders = await _host.OrderService().GetOrdersForBuyerAsync(Shopper, default);
        var order = orders.Single(o => o.Id == orderId);
        Assert.Equal(OrderStatus.AwaitingPayment, order.Status);
        Assert.Equal(PaymentStatus.AuthorizationExpired, order.Payment!.Status);
        await _host.Gateway.DidNotReceiveWithAnyArgs().CaptureAsync(default!, default, default!, default!, default);
    }

    [Fact]
    public async Task Fulfil_CaptureAndRenewalRefused_ExplainsWithPayPalDetails()
    {
        var orderId = await PlaceOrderAsync();
        GatewayAuthorizes();
        await _host.OrderService().PayAsync(Shopper, orderId, PaymentTestHost.TestCard, null, default);
        _host.Time.Now = _host.Time.Now.AddDays(4);
        _host.Gateway.ReauthorizeAsync(Arg.Any<string>(), Arg.Any<decimal>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new PaymentGatewayException(PaymentGatewayErrorKind.Rejected, "Reauthorization not allowed", 422, "UNPROCESSABLE_ENTITY", "dbg-reauth"));
        _host.Gateway.CaptureAsync(Arg.Any<string>(), Arg.Any<decimal>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new PaymentGatewayException(PaymentGatewayErrorKind.Rejected, "Authorization stale", 422, "UNPROCESSABLE_ENTITY", "dbg-capture"));
        _host.Gateway.GetAuthorizationAsync("AUTH-1", Arg.Any<CancellationToken>())
            .Returns(new GatewayAuthorization("AUTH-1", "CREATED", 44.99m, "USD", _host.Time.Now.AddDays(-4), _host.Time.Now.AddDays(25)));

        var ex = await Assert.ThrowsAsync<AuthorizationNotRenewableException>(() => _host.OrderService().FulfilAsync(orderId, default));

        Assert.Contains("Reauthorization not allowed", ex.Message);
        Assert.Contains("dbg-capture", ex.Message);
    }

    [Fact]
    public async Task Fulfil_UnknownCaptureOutcome_IsSettledByTheNextFulfilWithTheSameRequestId()
    {
        var orderId = await PlaceOrderAsync();
        GatewayAuthorizes();
        await _host.OrderService().PayAsync(Shopper, orderId, PaymentTestHost.TestCard, null, default);
        _host.Gateway.CaptureAsync(Arg.Any<string>(), Arg.Any<decimal>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(
                _ => throw new PaymentOutcomeUnknownException("timeout"),
                _ => new GatewayCapture("CAP-1", "COMPLETED", 44.99m, "USD", 1.60m, 43.39m, _host.Time.Now));

        var unknown = await _host.OrderService().FulfilAsync(orderId, default);
        var settled = await _host.OrderService().FulfilAsync(orderId, default);

        Assert.Equal(PaymentActionOutcome.OutcomeUnknown, unknown.Outcome);
        Assert.Equal(PaymentActionOutcome.Succeeded, settled.Outcome);
        var requestIds = _host.Gateway.ReceivedCalls().Where(c => c.GetMethodInfo().Name == nameof(IPaymentGateway.CaptureAsync))
            .Select(c => (string)c.GetArguments()[3]!).ToList();
        Assert.Equal(2, requestIds.Count);
        Assert.Equal(requestIds[0], requestIds[1]);
    }

    [Fact]
    public async Task Cancel_VoidsTheHold()
    {
        var orderId = await PlaceOrderAsync();
        GatewayAuthorizes();
        await _host.OrderService().PayAsync(Shopper, orderId, PaymentTestHost.TestCard, null, default);
        _host.Gateway.VoidAsync("AUTH-1", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new GatewayAuthorization("AUTH-1", "VOIDED", 44.99m, "USD", _host.Time.Now, null));

        var result = await _host.OrderService().CancelAsync(orderId, default);

        Assert.Equal(OrderStatus.Cancelled, result.Order.Status);
        Assert.Equal(PaymentStatus.Voided, result.Order.Payment!.Status);
    }

    [Fact]
    public async Task Refunds_PartialRefundsNeverExceedTheCapture_AndAKeyNeverRefundsTwice()
    {
        var orderId = await PlaceOrderAsync();
        GatewayAuthorizes();
        GatewayCaptures();
        await _host.OrderService().PayAsync(Shopper, orderId, PaymentTestHost.TestCard, null, default);
        await _host.OrderService().FulfilAsync(orderId, default);
        var n = 0;
        _host.Gateway.RefundAsync(Arg.Any<string>(), Arg.Any<decimal>(), "USD", Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci => new GatewayRefund("REF-" + Interlocked.Increment(ref n), "COMPLETED", ci.ArgAt<decimal>(1)));

        var r1 = await _host.OrderService().RefundAsync(Shopper, orderId, 20m, "key-1", default);
        var r1Again = await _host.OrderService().RefundAsync(Shopper, orderId, 20m, "key-1", default);
        var r2 = await _host.OrderService().RefundAsync(Shopper, orderId, 20m, "key-2", default);
        await Assert.ThrowsAsync<PaymentConflictException>(() => _host.OrderService().RefundAsync(Shopper, orderId, 5m, "key-3", default));
        await Assert.ThrowsAsync<PaymentConflictException>(() => _host.OrderService().RefundAsync(Shopper, orderId, 30m, "key-1", default));
        var rest = await _host.OrderService().RefundAsync(Shopper, orderId, null, "key-4", default);

        Assert.Equal(PaymentActionOutcome.Succeeded, r1.Outcome);
        Assert.Equal(PaymentActionOutcome.AlreadyDone, r1Again.Outcome);
        Assert.Equal(r1.Refund!.Id, r1Again.Refund!.Id);
        Assert.Equal(PaymentActionOutcome.Succeeded, r2.Outcome);
        Assert.Equal(4.99m, rest.Refund!.Amount);
        Assert.Equal(PaymentStatus.Refunded, rest.Order.Payment!.Status);
        Assert.Equal(0m, rest.Order.Payment.RefundableAmount);
        await _host.Gateway.Received(3).RefundAsync(Arg.Any<string>(), Arg.Any<decimal>(), "USD", Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Refund_RefusedByPayPal_ReleasesTheReservedAmount()
    {
        var orderId = await PlaceOrderAsync();
        GatewayAuthorizes();
        GatewayCaptures();
        await _host.OrderService().PayAsync(Shopper, orderId, PaymentTestHost.TestCard, null, default);
        await _host.OrderService().FulfilAsync(orderId, default);
        _host.Gateway.RefundAsync(Arg.Any<string>(), Arg.Any<decimal>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new PaymentGatewayException(PaymentGatewayErrorKind.Rejected, "Refund refused", 422));

        var refused = await _host.OrderService().RefundAsync(Shopper, orderId, 10m, "key-1", default);

        Assert.Equal(PaymentActionOutcome.Declined, refused.Outcome);
        Assert.Equal(RefundStatus.Failed, refused.Refund!.Status);
        Assert.Equal(44.99m, refused.Order.Payment!.RefundableAmount);
    }
}

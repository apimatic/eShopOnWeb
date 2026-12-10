using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.Infrastructure.Data;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.Payments;

public class OrderPaymentServiceTests
{
    private readonly PaymentTestHarness _h = new();

    [Fact]
    public async Task PlaceOrder_UsesCatalogPrices_AndStartsAwaitingPayment()
    {
        var order = await _h.Scope().Orders.PlaceOrderAsync(PaymentTestHarness.Buyer,
            new[] { new OrderLineRequest(1, 2), new OrderLineRequest(2, 1), new OrderLineRequest(1, 1) },
            new Address("", "", "", "", ""), CancellationToken.None);

        Assert.Equal(OrderStatus.AwaitingPayment, order.Status);
        Assert.Equal(3 * 8.50m + 19.50m, order.Total());
        Assert.Equal(2, order.OrderItems.Count);
    }

    [Fact]
    public async Task Pay_HoldsExactOrderTotal_AndASecondPayIsRefusedWithoutCallingPayPal()
    {
        var order = await _h.PlaceAndPayAsync();

        Assert.Equal(OrderStatus.PaymentAuthorized, order.Status);
        Assert.Equal(PaymentStatus.Authorized, order.Payment!.Status);
        Assert.Equal(36.50m, order.Payment.Amount);

        var ex = await Assert.ThrowsAsync<PaymentException>(() =>
            _h.Scope().Orders.PayAsync(PaymentTestHarness.Buyer, order.Id, PaymentTestHarness.TestCard(), null, CancellationToken.None));
        Assert.Equal(PaymentErrorCode.InvalidState, ex.Code);
        Assert.Single(_h.Gateway.Calls, c => c.StartsWith("authorize:"));
    }

    [Fact]
    public async Task ConcurrentPays_OnlyOneReachesPayPal()
    {
        var s = _h.Scope();
        var order = await s.Orders.PlaceOrderAsync(PaymentTestHarness.Buyer, new[] { new OrderLineRequest(1, 1) },
            new Address("", "", "", "", ""), CancellationToken.None);

        // The first request has claimed the authorization but not finished; the double-click arrives now.
        using (var db = _h.NewContext())
        {
            var claims = new OperationClaimStore(db, _h.Clock);
            var first = await claims.TryClaimAsync(new OperationClaim($"authorize:{order.Id}", $"order:{order.Id}", "authorize", "rid-1", 8.50m, _h.Clock.Now), CancellationToken.None);
            Assert.True(first.Acquired);
        }

        var ex = await Assert.ThrowsAsync<PaymentException>(() =>
            _h.Scope().Orders.PayAsync(PaymentTestHarness.Buyer, order.Id, PaymentTestHarness.TestCard(), null, CancellationToken.None));
        Assert.Equal(PaymentErrorCode.OperationInProgress, ex.Code);
        Assert.Empty(_h.Gateway.Calls);
    }

    [Fact]
    public async Task Pay_OtherShoppersOrder_IsNotFound()
    {
        var s = _h.Scope();
        var order = await s.Orders.PlaceOrderAsync(PaymentTestHarness.Buyer, new[] { new OrderLineRequest(1, 1) },
            new Address("", "", "", "", ""), CancellationToken.None);

        var ex = await Assert.ThrowsAsync<PaymentException>(() =>
            _h.Scope().Orders.PayAsync(PaymentTestHarness.OtherBuyer, order.Id, PaymentTestHarness.TestCard(), null, CancellationToken.None));
        Assert.Equal(PaymentErrorCode.NotFound, ex.Code);
    }

    [Fact]
    public async Task Pay_UnknownOutcome_IsReplayedWithTheSameRequestId()
    {
        var s = _h.Scope();
        var order = await s.Orders.PlaceOrderAsync(PaymentTestHarness.Buyer, new[] { new OrderLineRequest(1, 1) },
            new Address("", "", "", "", ""), CancellationToken.None);

        _h.Gateway.FailAuthorize = _ => new PaymentException(PaymentErrorCode.OutcomeUnknown, "lost");
        var ex = await Assert.ThrowsAsync<PaymentException>(() =>
            _h.Scope().Orders.PayAsync(PaymentTestHarness.Buyer, order.Id, PaymentTestHarness.TestCard(), null, CancellationToken.None));
        Assert.Equal(PaymentErrorCode.OutcomeUnknown, ex.Code);

        _h.Gateway.FailAuthorize = null;
        var paid = await _h.Scope().Orders.PayAsync(PaymentTestHarness.Buyer, order.Id, PaymentTestHarness.TestCard(), null, CancellationToken.None);

        Assert.Equal(OrderStatus.PaymentAuthorized, paid.Status);
        var requestIds = _h.Gateway.Calls.Where(c => c.StartsWith("authorize:")).Distinct().ToList();
        Assert.Single(requestIds); // both attempts used one PayPal-Request-Id
    }

    [Fact]
    public async Task Pay_DefiniteDecline_ReleasesTheClaimSoTheShopperCanRetry()
    {
        var s = _h.Scope();
        var order = await s.Orders.PlaceOrderAsync(PaymentTestHarness.Buyer, new[] { new OrderLineRequest(1, 1) },
            new Address("", "", "", "", ""), CancellationToken.None);

        _h.Gateway.FailAuthorize = _ => new PaymentException(PaymentErrorCode.Declined, "declined");
        await Assert.ThrowsAsync<PaymentException>(() =>
            _h.Scope().Orders.PayAsync(PaymentTestHarness.Buyer, order.Id, PaymentTestHarness.TestCard(), null, CancellationToken.None));

        _h.Gateway.FailAuthorize = null;
        var paid = await _h.Scope().Orders.PayAsync(PaymentTestHarness.Buyer, order.Id, PaymentTestHarness.TestCard(), null, CancellationToken.None);
        Assert.Equal(OrderStatus.PaymentAuthorized, paid.Status);
    }

    [Fact]
    public async Task Fulfil_CapturesOnce_AndRecordsFeeAndNet()
    {
        var order = await _h.PlaceAndPayAsync();

        var fulfilled = await _h.Scope().Orders.FulfilAsync(order.Id, CancellationToken.None);
        var again = await _h.Scope().Orders.FulfilAsync(order.Id, CancellationToken.None);

        Assert.Equal(OrderStatus.Fulfilled, fulfilled.Status);
        Assert.Equal(36.50m, fulfilled.Payment!.CapturedAmount);
        Assert.Equal(1.23m, fulfilled.Payment.ProviderFee);
        Assert.Equal(35.27m, fulfilled.Payment.NetAmount);
        Assert.Equal(OrderStatus.Fulfilled, again.Status);
        Assert.Single(_h.Gateway.Calls, c => c.StartsWith("capture:"));
    }

    [Fact]
    public async Task Fulfil_StaleAuthorization_IsReauthorizedThenCaptured()
    {
        var order = await _h.PlaceAndPayAsync();
        _h.Clock.Now = _h.Clock.Now.AddDays(5); // past the 3-day honor period

        var fulfilled = await _h.Scope().Orders.FulfilAsync(order.Id, CancellationToken.None);

        Assert.Equal(OrderStatus.Fulfilled, fulfilled.Status);
        Assert.NotNull(fulfilled.Payment!.ReauthorizedAt);
        Assert.NotEqual(order.Payment!.AuthorizationId, fulfilled.Payment.AuthorizationId);
        var reauthIndex = _h.Gateway.Calls.FindIndex(c => c.StartsWith("reauthorize:"));
        var captureIndex = _h.Gateway.Calls.FindIndex(c => c.StartsWith("capture:"));
        Assert.True(reauthIndex >= 0 && reauthIndex < captureIndex);
        Assert.Contains($"capture:capture-{fulfilled.Payment.AuthorizationId}", _h.Gateway.Calls);
    }

    [Fact]
    public async Task Fulfil_AuthorizationPastReauthorizationWindow_FailsWithOperatorActionableError()
    {
        var order = await _h.PlaceAndPayAsync();
        _h.Clock.Now = _h.Clock.Now.AddDays(30);

        var ex = await Assert.ThrowsAsync<PaymentException>(() => _h.Scope().Orders.FulfilAsync(order.Id, CancellationToken.None));

        Assert.Equal(PaymentErrorCode.AuthorizationNotRenewable, ex.Code);
        Assert.Contains("Cancel the order", ex.Message);
        Assert.DoesNotContain(_h.Gateway.Calls, c => c.StartsWith("capture:") || c.StartsWith("reauthorize:"));

        // The operator can act on it: cancelling releases the hold.
        var cancelled = await _h.Scope().Orders.CancelAsync(order.Id, CancellationToken.None);
        Assert.Equal(OrderStatus.Cancelled, cancelled.Status);
    }

    [Fact]
    public async Task Fulfil_ReauthorizationRefused_FailsWithOperatorActionableError()
    {
        var order = await _h.PlaceAndPayAsync();
        _h.Clock.Now = _h.Clock.Now.AddDays(4);
        _h.Gateway.FailReauthorize = _ => new PaymentException(PaymentErrorCode.ProviderRejected, "refused",
            providerDebugId: "dbg-1", providerIssue: "REAUTHORIZATION_NOT_ALLOWED");

        var ex = await Assert.ThrowsAsync<PaymentException>(() => _h.Scope().Orders.FulfilAsync(order.Id, CancellationToken.None));

        Assert.Equal(PaymentErrorCode.AuthorizationNotRenewable, ex.Code);
        Assert.Contains("REAUTHORIZATION_NOT_ALLOWED", ex.Message);
        Assert.Contains("dbg-1", ex.Message);
        var reloaded = (await _h.Scope().Orders.ListBuyerOrdersAsync(PaymentTestHarness.Buyer, CancellationToken.None)).Single();
        Assert.Equal(OrderStatus.PaymentAuthorized, reloaded.Status);
    }

    [Fact]
    public async Task Cancel_VoidsTheHold_AndFulfilIsThenRefused()
    {
        var order = await _h.PlaceAndPayAsync();

        var cancelled = await _h.Scope().Orders.CancelAsync(order.Id, CancellationToken.None);
        Assert.Equal(OrderStatus.Cancelled, cancelled.Status);
        Assert.Equal(PaymentStatus.Voided, cancelled.Payment!.Status);

        var ex = await Assert.ThrowsAsync<PaymentException>(() => _h.Scope().Orders.FulfilAsync(order.Id, CancellationToken.None));
        Assert.Equal(PaymentErrorCode.InvalidState, ex.Code);
        Assert.DoesNotContain(_h.Gateway.Calls, c => c.StartsWith("capture:"));
    }

    [Fact]
    public async Task Refunds_SameKeyIsIdempotent_DistinctKeysAreSeparate_AndNeverExceedTheCapture()
    {
        var order = await _h.PlaceAndPayAsync();
        await _h.Scope().Orders.FulfilAsync(order.Id, CancellationToken.None);

        var first = await _h.Scope().Orders.RefundAsync(PaymentTestHarness.Buyer, order.Id, 10m, "key-a", null, CancellationToken.None);
        var repeat = await _h.Scope().Orders.RefundAsync(PaymentTestHarness.Buyer, order.Id, 10m, "key-a", null, CancellationToken.None);
        var second = await _h.Scope().Orders.RefundAsync(PaymentTestHarness.Buyer, order.Id, 20m, "key-b", null, CancellationToken.None);

        Assert.True(first.Created);
        Assert.False(repeat.Created);
        Assert.Equal(first.Refund.ProviderRefundId, repeat.Refund.ProviderRefundId);
        Assert.NotEqual(first.Refund.ProviderRefundId, second.Refund.ProviderRefundId);
        Assert.Equal(2, _h.Gateway.Calls.Count(c => c.StartsWith("refund:")));

        var tooMuch = await Assert.ThrowsAsync<PaymentException>(() =>
            _h.Scope().Orders.RefundAsync(PaymentTestHarness.Buyer, order.Id, 7m, "key-c", null, CancellationToken.None));
        Assert.Equal(PaymentErrorCode.RefundExceedsCapturedAmount, tooMuch.Code);

        var rest = await _h.Scope().Orders.RefundAsync(PaymentTestHarness.Buyer, order.Id, null, "key-d", null, CancellationToken.None);
        Assert.Equal(6.50m, rest.Refund.Amount);
        Assert.Equal(PaymentStatus.Refunded, rest.Order.Payment!.Status);

        // Repeating the full refund under its key returns the same refund rather than "nothing left".
        var restAgain = await _h.Scope().Orders.RefundAsync(PaymentTestHarness.Buyer, order.Id, null, "key-d", null, CancellationToken.None);
        Assert.False(restAgain.Created);
        Assert.Equal(rest.Refund.ProviderRefundId, restAgain.Refund.ProviderRefundId);

        var nothingLeft = await Assert.ThrowsAsync<PaymentException>(() =>
            _h.Scope().Orders.RefundAsync(PaymentTestHarness.Buyer, order.Id, null, "key-e", null, CancellationToken.None));
        Assert.Equal(PaymentErrorCode.RefundExceedsCapturedAmount, nothingLeft.Code);
    }

    [Fact]
    public async Task Refund_ReusedKeyWithDifferentAmount_IsRejected()
    {
        var order = await _h.PlaceAndPayAsync();
        await _h.Scope().Orders.FulfilAsync(order.Id, CancellationToken.None);
        await _h.Scope().Orders.RefundAsync(PaymentTestHarness.Buyer, order.Id, 1m, "key-a", null, CancellationToken.None);

        var ex = await Assert.ThrowsAsync<PaymentException>(() =>
            _h.Scope().Orders.RefundAsync(PaymentTestHarness.Buyer, order.Id, 2m, "key-a", null, CancellationToken.None));
        Assert.Equal(PaymentErrorCode.IdempotencyKeyReused, ex.Code);
    }

    [Fact]
    public async Task Refund_InFlightClaimCountsAgainstTheBalance()
    {
        var order = await _h.PlaceAndPayAsync();
        await _h.Scope().Orders.FulfilAsync(order.Id, CancellationToken.None);

        // Another refund of 30.00 is in flight (claimed, PayPal not answered yet).
        using (var db = _h.NewContext())
        {
            await new OperationClaimStore(db, _h.Clock).TryClaimAsync(
                new OperationClaim($"refund:{order.Id}:inflight", $"refunds:{order.Id}", "refund", "rid", 30m, _h.Clock.Now), CancellationToken.None);
        }

        var ex = await Assert.ThrowsAsync<PaymentException>(() =>
            _h.Scope().Orders.RefundAsync(PaymentTestHarness.Buyer, order.Id, 10m, "key-x", null, CancellationToken.None));
        Assert.Equal(PaymentErrorCode.RefundExceedsCapturedAmount, ex.Code);
        Assert.DoesNotContain(_h.Gateway.Calls, c => c.StartsWith("refund:"));
    }

    [Fact]
    public async Task Refund_UnknownOutcome_ReplaysUnderTheSameRequestId()
    {
        var order = await _h.PlaceAndPayAsync();
        await _h.Scope().Orders.FulfilAsync(order.Id, CancellationToken.None);

        _h.Gateway.FailRefund = _ => new PaymentException(PaymentErrorCode.OutcomeUnknown, "lost");
        await Assert.ThrowsAsync<PaymentException>(() =>
            _h.Scope().Orders.RefundAsync(PaymentTestHarness.Buyer, order.Id, 5m, "key-u", null, CancellationToken.None));
        _h.Gateway.FailRefund = null;

        var settled = await _h.Scope().Orders.RefundAsync(PaymentTestHarness.Buyer, order.Id, 5m, "key-u", null, CancellationToken.None);

        Assert.Equal(5m, settled.Refund.Amount);
        Assert.Single(_h.Gateway.Calls.Where(c => c.StartsWith("refund:")).Distinct());
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentMethodAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Specifications;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public sealed record OrderLineRequest(int CatalogItemId, int Quantity);

public sealed record RefundOutcome(Order Order, PaymentRefund Refund, bool Created);

/// <summary>
/// Places orders and moves their money: authorize (hold) at checkout, capture at fulfilment, void on cancel, refund
/// on return. Every provider write is preceded by a durable claim so a repeated request can never move money twice.
/// </summary>
public sealed class OrderPaymentService
{
    /// <summary>PayPal honours an authorization for 3 days; after that it must be reauthorized before capture.</summary>
    public static readonly TimeSpan HonorPeriod = TimeSpan.FromDays(3);

    /// <summary>An authorization can be renewed until 29 days after it was first created, never after.</summary>
    public static readonly TimeSpan ReauthorizationWindow = TimeSpan.FromDays(29);

    private const int MaxLinesPerOrder = 100;
    private const int MaxUnitsPerLine = 1000;

    private readonly IRepository<Order> _orders;
    private readonly IReadRepository<CatalogItem> _catalog;
    private readonly IReadRepository<SavedPaymentMethod> _savedCards;
    private readonly IOperationClaimStore _claims;
    private readonly IPaymentGateway _gateway;
    private readonly IUriComposer _uriComposer;
    private readonly TimeProvider _clock;
    private readonly IAppLogger<OrderPaymentService> _logger;

    public OrderPaymentService(IRepository<Order> orders, IReadRepository<CatalogItem> catalog,
        IReadRepository<SavedPaymentMethod> savedCards, IOperationClaimStore claims, IPaymentGateway gateway,
        IUriComposer uriComposer, TimeProvider clock, IAppLogger<OrderPaymentService> logger)
    {
        _orders = orders;
        _catalog = catalog;
        _savedCards = savedCards;
        _claims = claims;
        _gateway = gateway;
        _uriComposer = uriComposer;
        _clock = clock;
        _logger = logger;
    }

    private DateTimeOffset Now => _clock.GetUtcNow();

    // ---------------------------------------------------------------- place

    public async Task<Order> PlaceOrderAsync(string buyerId, IReadOnlyList<OrderLineRequest> lines, Address shipTo,
        CancellationToken cancellationToken)
    {
        if (lines is null || lines.Count == 0)
            throw Validation("An order needs at least one item.");
        if (lines.Count > MaxLinesPerOrder)
            throw Validation($"An order may contain at most {MaxLinesPerOrder} lines.");
        if (lines.Any(l => l.Quantity < 1 || l.Quantity > MaxUnitsPerLine))
            throw Validation($"Each quantity must be between 1 and {MaxUnitsPerLine}.");

        // The same catalog item listed twice becomes one line.
        var merged = lines.GroupBy(l => l.CatalogItemId)
            .Select(g => new OrderLineRequest(g.Key, g.Sum(l => l.Quantity)))
            .ToList();

        var ids = merged.Select(l => l.CatalogItemId).ToArray();
        var catalogItems = await _catalog.ListAsync(new CatalogItemsSpecification(ids), cancellationToken);
        var missing = ids.Except(catalogItems.Select(c => c.Id)).ToList();
        if (missing.Count > 0)
            throw new PaymentException(PaymentErrorCode.NotFound, $"Unknown catalog item id(s): {string.Join(", ", missing)}.");

        // Amounts come from catalog prices, never from the caller.
        var items = merged.Select(line =>
        {
            var catalogItem = catalogItems.First(c => c.Id == line.CatalogItemId);
            var ordered = new CatalogItemOrdered(catalogItem.Id, catalogItem.Name, _uriComposer.ComposePicUri(catalogItem.PictureUri));
            return new OrderItem(ordered, catalogItem.Price, line.Quantity);
        }).ToList();

        var order = new Order(buyerId, shipTo, items);
        if (order.Total() <= 0m)
            throw Validation("The order total must be greater than zero.");

        await _orders.AddAsync(order, cancellationToken);
        _logger.LogInformation("Order {OrderId} placed by buyer with {LineCount} line(s), total {Total} {Currency}.",
            order.Id, items.Count, order.Total(), _gateway.Currency);
        return order;
    }

    public async Task<IReadOnlyList<Order>> ListBuyerOrdersAsync(string buyerId, CancellationToken cancellationToken) =>
        await _orders.ListAsync(new CustomerOrdersWithPaymentSpecification(buyerId), cancellationToken);

    // ---------------------------------------------------------------- pay (authorize)

    public async Task<Order> PayAsync(string buyerId, int orderId, CardDetails? card, int? paymentMethodId,
        CancellationToken cancellationToken)
    {
        if ((card is null) == (paymentMethodId is null))
            throw Validation("Provide either card details or a saved paymentMethodId (exactly one).");
        if (card is not null)
            SavedCardService.ValidateCard(card, Now);

        var order = await LoadOwnedOrderAsync(orderId, buyerId, cancellationToken);
        if (order.Status != OrderStatus.AwaitingPayment)
            throw new PaymentException(PaymentErrorCode.InvalidState,
                $"Order {orderId} is {order.Status}; it can only be paid while awaiting payment.");

        SavedPaymentMethod? savedCard = null;
        if (paymentMethodId is not null)
        {
            // The saved card must be one this app saved for THIS shopper and not removed.
            savedCard = await _savedCards.FirstOrDefaultAsync(
                new SavedPaymentMethodByIdForBuyerSpecification(paymentMethodId.Value, buyerId), cancellationToken);
            if (savedCard is null || savedCard.IsDeleted)
                throw new PaymentException(PaymentErrorCode.NotFound, $"Saved payment method {paymentMethodId} was not found.");
        }

        var total = order.Total();
        var currency = _gateway.Currency;

        var claimResult = await _claims.ClaimOrResumeAsync(
            new OperationClaim($"authorize:{orderId}", $"order:{orderId}", "authorize", OperationClaims.NewRequestId(), total, Now),
            Now, cancellationToken);
        switch (claimResult.Outcome)
        {
            case ClaimOutcome.AlreadyCompleted:
                throw new PaymentException(PaymentErrorCode.InvalidState, $"Order {orderId} has already been paid.");
            case ClaimOutcome.Busy:
            case ClaimOutcome.HeldByOtherOperation:
                throw new PaymentException(PaymentErrorCode.OperationInProgress,
                    $"A payment for order {orderId} is already being processed.");
        }

        var claim = claimResult.Claim;
        var payment = order.BeginPayment(currency);
        // A resumed claim replays the earlier attempt under the same PayPal request id (and invoice id).
        var invoiceId = payment.AttemptRequestId == claim.RequestId && payment.InvoiceId is not null
            ? payment.InvoiceId
            : $"eshop-{orderId}-{claim.RequestId}";
        payment.BeginAuthorization(claim.RequestId, invoiceId, total, currency, savedCard?.Id, Now);
        payment.RecordCardDisplay(savedCard?.Brand, savedCard?.LastDigits ?? card?.LastDigits);
        await _orders.UpdateAsync(order, cancellationToken);

        AuthorizationResult result;
        try
        {
            result = await _gateway.AuthorizeAsync(new AuthorizePaymentCommand(
                claim.RequestId, orderId, invoiceId, total, currency, $"eShopOnWeb order {orderId}",
                card, savedCard?.ProviderTokenId), cancellationToken);
        }
        catch (PaymentException ex) when (ex.Code == PaymentErrorCode.OutcomeUnknown)
        {
            payment.MarkOutcomeUnknown(ex.Message, Now);
            await _orders.UpdateAsync(order, CancellationToken.None);
            await _claims.MarkUnknownAsync(claim, CancellationToken.None);
            throw;
        }
        catch (PaymentException ex)
        {
            payment.MarkFailed(ex.Message, Now);
            await _orders.UpdateAsync(order, CancellationToken.None);
            await _claims.ReleaseAsync(claim, CancellationToken.None);
            throw;
        }

        // The hold must equal the order total to the cent, in the configured currency.
        if (result.Amount != total || !string.Equals(result.Currency, currency, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning("Order {OrderId}: PayPal held {Held} {HeldCurrency} but the order total is {Total} {Currency}; voiding authorization {AuthorizationId}.",
                orderId, result.Amount, result.Currency, total, currency, result.AuthorizationId);
            await TryVoidQuietlyAsync(result.AuthorizationId);
            payment.MarkFailed("The amount held did not match the order total; the hold was released.", Now);
            await _orders.UpdateAsync(order, CancellationToken.None);
            await _claims.ReleaseAsync(claim, CancellationToken.None);
            throw new PaymentException(PaymentErrorCode.ProviderRejected,
                "The amount held did not match the order total; the hold was released. Please try again.");
        }

        var approved = string.Equals(result.AuthorizationStatus, "CREATED", StringComparison.OrdinalIgnoreCase);
        payment.RecordAuthorization(result, approved, Now);
        if (approved) order.MarkPaymentAuthorized(); else order.MarkPaymentPending();
        await _orders.UpdateAsync(order, CancellationToken.None);
        await _claims.CompleteAsync(claim, result.AuthorizationId, CancellationToken.None);

        _logger.LogInformation("Order {OrderId} authorized: PayPal order {PayPalOrderId}, authorization {AuthorizationId} ({Status}), {Amount} {Currency}.",
            orderId, result.ProviderOrderId, result.AuthorizationId, result.AuthorizationStatus, result.Amount, result.Currency);
        return order;
    }

    // ---------------------------------------------------------------- fulfil (capture)

    public async Task<Order> FulfilAsync(int orderId, CancellationToken cancellationToken)
    {
        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (order.Status == OrderStatus.Fulfilled)
            return order; // already captured — never capture twice

        if (order.Status is not (OrderStatus.PaymentAuthorized or OrderStatus.PaymentPending))
            throw new PaymentException(PaymentErrorCode.InvalidState, order.Status == OrderStatus.AwaitingPayment
                ? $"Order {orderId} has no payment hold to capture; the shopper has not paid it yet."
                : $"Order {orderId} is {order.Status} and cannot be fulfilled.");

        var payment = order.Payment!;
        var claimResult = await _claims.ClaimOrResumeAsync(
            new OperationClaim($"settle:{orderId}", $"order:{orderId}", "capture", OperationClaims.NewRequestId(), payment.Amount, Now),
            Now, cancellationToken);
        switch (claimResult.Outcome)
        {
            case ClaimOutcome.AlreadyCompleted:
                return await LoadOrderAsync(orderId, cancellationToken);
            case ClaimOutcome.HeldByOtherOperation:
                throw new PaymentException(PaymentErrorCode.InvalidState, $"Order {orderId} is being cancelled and cannot be fulfilled.");
            case ClaimOutcome.Busy:
                throw new PaymentException(PaymentErrorCode.OperationInProgress, $"Order {orderId} is already being fulfilled.");
        }
        var claim = claimResult.Claim;

        try
        {
            var authorization = await _gateway.GetAuthorizationAsync(payment.AuthorizationId!, cancellationToken);
            payment.RecordAuthorizationState(authorization, Now);
            var status = authorization.Status.ToUpperInvariant();

            switch (status)
            {
                case "VOIDED":
                case "DENIED":
                    throw new PaymentException(PaymentErrorCode.InvalidState,
                        $"Authorization {authorization.AuthorizationId} is {status} at PayPal; order {orderId} cannot be fulfilled. Ask the shopper to pay again.");
                case "PENDING":
                    throw new PaymentException(PaymentErrorCode.InvalidState,
                        $"Authorization {authorization.AuthorizationId} is still pending review at PayPal; try fulfilling order {orderId} later.");
                case "CREATED":
                    if (order.Status == OrderStatus.PaymentPending)
                    {
                        payment.MarkAuthorizationApproved(Now);
                        order.MarkPaymentAuthorized();
                    }
                    if (IsPastHonorPeriod(payment))
                    {
                        await RenewAuthorizationAsync(order, payment, null, cancellationToken);
                    }
                    break;
                // CAPTURED / PARTIALLY_CAPTURED: an earlier capture's outcome was lost; replaying the capture with
                // the same request id below returns PayPal's record of it instead of capturing again.
            }

            var capture = await CaptureWithRenewalAsync(order, payment, cancellationToken);
            var captureStatus = capture.Status.ToUpperInvariant();
            if (captureStatus is "DECLINED" or "FAILED")
            {
                throw new PaymentException(PaymentErrorCode.Declined,
                    $"PayPal reported the capture of order {orderId} as {captureStatus}{(capture.StatusReason is null ? "" : $" ({capture.StatusReason})")}.");
            }

            payment.RecordCapture(capture, Now);
            order.MarkFulfilled(Now);
            await _orders.UpdateAsync(order, CancellationToken.None);
            await _claims.CompleteAsync(claim, capture.CaptureId, CancellationToken.None);

            _logger.LogInformation("Order {OrderId} fulfilled: capture {CaptureId} ({Status}) gross {Gross} fee {Fee} net {Net} {Currency}.",
                orderId, capture.CaptureId, capture.Status, capture.Amount, capture.ProviderFee?.ToString() ?? "n/a",
                capture.NetAmount?.ToString() ?? "n/a", capture.Currency);
            return order;
        }
        catch (PaymentException ex) when (ex.Code == PaymentErrorCode.OutcomeUnknown)
        {
            payment.MarkOutcomeUnknown(ex.Message, Now);
            await _orders.UpdateAsync(order, CancellationToken.None);
            await _claims.MarkUnknownAsync(claim, CancellationToken.None);
            throw;
        }
        catch (PaymentException ex)
        {
            payment.MarkFailed(ex.Message, Now);
            await _orders.UpdateAsync(order, CancellationToken.None);
            await _claims.ReleaseAsync(claim, CancellationToken.None);
            throw;
        }
    }

    private bool IsPastHonorPeriod(OrderPayment payment)
    {
        var start = payment.AuthorizedAt ?? payment.OriginalAuthorizedAt;
        return start is not null && Now > start.Value + HonorPeriod;
    }

    private async Task<CaptureResult> CaptureWithRenewalAsync(Order order, OrderPayment payment, CancellationToken cancellationToken)
    {
        var authorizationId = payment.AuthorizationId!;
        try
        {
            return await _gateway.CaptureAsync(authorizationId, payment.Amount, payment.Currency, payment.InvoiceId!,
                $"capture-{authorizationId}", cancellationToken);
        }
        catch (PaymentException ex) when (ex.Code == PaymentErrorCode.ProviderRejected && payment.ReauthorizedAt is null)
        {
            // PayPal refused to capture a hold we believed was fresh: it may have gone stale. Renew it once, then
            // capture the renewed hold.
            _logger.LogWarning("Order {OrderId}: capture of authorization {AuthorizationId} was refused ({Issue}, debug id {DebugId}); trying one reauthorization.",
                order.Id, authorizationId, ex.ProviderIssue ?? "no issue code", ex.ProviderDebugId ?? "n/a");
            await RenewAuthorizationAsync(order, payment, ex, cancellationToken);
            var renewedId = payment.AuthorizationId!;
            return await _gateway.CaptureAsync(renewedId, payment.Amount, payment.Currency, payment.InvoiceId!,
                $"capture-{renewedId}", cancellationToken);
        }
    }

    private async Task RenewAuthorizationAsync(Order order, OrderPayment payment, PaymentException? captureFailure,
        CancellationToken cancellationToken)
    {
        var authorizationId = payment.AuthorizationId!;
        var original = payment.OriginalAuthorizedAt ?? payment.AuthorizedAt ?? Now;

        if (Now >= original + ReauthorizationWindow)
        {
            throw new PaymentException(PaymentErrorCode.AuthorizationNotRenewable,
                $"The payment hold for order {order.Id} (authorization {authorizationId}, first placed {original:yyyy-MM-dd HH:mm} UTC) " +
                $"is older than PayPal's {ReauthorizationWindow.TotalDays:0}-day limit and can no longer be renewed, so the money cannot be captured. " +
                "Cancel the order to release the hold, then ask the shopper to place and pay a new order.");
        }

        if (payment.ReauthorizedAt is not null)
        {
            throw new PaymentException(PaymentErrorCode.AuthorizationNotRenewable,
                $"The payment hold for order {order.Id} was already renewed once (on {payment.ReauthorizedAt:yyyy-MM-dd HH:mm} UTC) and has gone stale again; " +
                "PayPal allows only one renewal. Cancel the order to release the hold, then ask the shopper to pay again.");
        }

        var claimResult = await _claims.ClaimOrResumeAsync(
            new OperationClaim($"reauthorize:{authorizationId}", $"order:{order.Id}", "reauthorize", $"reauth-{authorizationId}", payment.Amount, Now),
            Now, cancellationToken);
        if (!claimResult.MayProceed)
        {
            throw new PaymentException(claimResult.Outcome == ClaimOutcome.Busy ? PaymentErrorCode.OperationInProgress : PaymentErrorCode.AuthorizationNotRenewable,
                $"Authorization {authorizationId} of order {order.Id} has already been renewed once and cannot be renewed again. " +
                "Cancel the order to release the hold, then ask the shopper to pay again.");
        }
        var claim = claimResult.Claim;

        AuthorizationState renewed;
        try
        {
            renewed = await _gateway.ReauthorizeAsync(authorizationId, payment.Amount, payment.Currency, claim.RequestId, cancellationToken);
        }
        catch (PaymentException ex) when (ex.Code == PaymentErrorCode.OutcomeUnknown)
        {
            await _claims.MarkUnknownAsync(claim, CancellationToken.None);
            throw;
        }
        catch (PaymentException ex) when (ex.Code is PaymentErrorCode.ProviderRejected or PaymentErrorCode.Declined
                                              or PaymentErrorCode.InvalidState or PaymentErrorCode.NotFound)
        {
            await _claims.ReleaseAsync(claim, CancellationToken.None);
            var reason = captureFailure is null ? "" : $" PayPal refused the capture ({captureFailure.ProviderIssue ?? captureFailure.Message}) and";
            throw new PaymentException(PaymentErrorCode.AuthorizationNotRenewable,
                $"The payment hold for order {order.Id} (authorization {authorizationId}) has gone stale and could not be renewed:{reason} " +
                $"PayPal refused the reauthorization ({ex.ProviderIssue ?? ex.Message}; PayPal debug id {ex.ProviderDebugId ?? "n/a"}). " +
                "Cancel the order to release the hold, then ask the shopper to pay again.",
                ex, ex.ProviderDebugId, ex.ProviderIssue, ex.ProviderStatusCode);
        }
        catch (PaymentException)
        {
            await _claims.ReleaseAsync(claim, CancellationToken.None);
            throw;
        }

        var renewedStatus = renewed.Status.ToUpperInvariant();
        if (renewedStatus is not ("CREATED" or "PENDING"))
        {
            await _claims.CompleteAsync(claim, renewed.AuthorizationId, CancellationToken.None);
            throw new PaymentException(PaymentErrorCode.AuthorizationNotRenewable,
                $"PayPal answered the renewal of the hold for order {order.Id} with status {renewedStatus}. " +
                "Cancel the order to release the hold, then ask the shopper to pay again.");
        }

        payment.RecordReauthorization(renewed, Now);
        await _orders.UpdateAsync(order, CancellationToken.None);
        await _claims.CompleteAsync(claim, renewed.AuthorizationId, CancellationToken.None);
        _logger.LogInformation("Order {OrderId}: authorization {OldAuthorizationId} renewed as {NewAuthorizationId} ({Status}).",
            order.Id, authorizationId, renewed.AuthorizationId, renewed.Status);
    }

    // ---------------------------------------------------------------- cancel (void)

    public async Task<Order> CancelAsync(int orderId, CancellationToken cancellationToken)
    {
        var order = await LoadOrderAsync(orderId, cancellationToken);
        switch (order.Status)
        {
            case OrderStatus.Cancelled:
                return order;
            case OrderStatus.Fulfilled:
                throw new PaymentException(PaymentErrorCode.InvalidState,
                    $"Order {orderId} has been fulfilled and its payment captured; refund it instead of cancelling.");
            case OrderStatus.AwaitingPayment:
                if (order.Payment?.Status == PaymentStatus.OutcomeUnknown)
                    throw new PaymentException(PaymentErrorCode.InvalidState,
                        $"The outcome of order {orderId}'s last payment attempt is unknown; it is settled when the shopper repeats the payment request. Cancel after that.");
                // No hold exists, so no money ever moved.
                order.MarkCancelled(Now);
                await _orders.UpdateAsync(order, cancellationToken);
                return order;
        }

        var payment = order.Payment!;
        var authorizationId = payment.AuthorizationId!;
        var claimResult = await _claims.ClaimOrResumeAsync(
            new OperationClaim($"settle:{orderId}", $"order:{orderId}", "void", $"void-{authorizationId}", payment.Amount, Now),
            Now, cancellationToken);
        switch (claimResult.Outcome)
        {
            case ClaimOutcome.AlreadyCompleted:
                return await LoadOrderAsync(orderId, cancellationToken);
            case ClaimOutcome.HeldByOtherOperation:
                throw new PaymentException(PaymentErrorCode.InvalidState, $"Order {orderId} is being fulfilled and cannot be cancelled.");
            case ClaimOutcome.Busy:
                throw new PaymentException(PaymentErrorCode.OperationInProgress, $"Order {orderId} is already being cancelled.");
        }
        var claim = claimResult.Claim;

        AuthorizationState state;
        try
        {
            state = await _gateway.VoidAsync(authorizationId, claim.RequestId, cancellationToken);
        }
        catch (PaymentException ex) when (ex.Code == PaymentErrorCode.OutcomeUnknown)
        {
            await _claims.MarkUnknownAsync(claim, CancellationToken.None);
            throw;
        }
        catch (PaymentException)
        {
            await _claims.ReleaseAsync(claim, CancellationToken.None);
            throw;
        }

        if (!string.Equals(state.Status, "VOIDED", StringComparison.OrdinalIgnoreCase))
        {
            payment.RecordAuthorizationState(state, Now);
            await _orders.UpdateAsync(order, CancellationToken.None);
            await _claims.ReleaseAsync(claim, CancellationToken.None);
            throw new PaymentException(PaymentErrorCode.InvalidState,
                $"PayPal reports authorization {authorizationId} as {state.Status}; the hold could not be released.");
        }

        payment.RecordVoid(state, Now);
        order.MarkCancelled(Now);
        await _orders.UpdateAsync(order, CancellationToken.None);
        await _claims.CompleteAsync(claim, authorizationId, CancellationToken.None);
        _logger.LogInformation("Order {OrderId} cancelled: authorization {AuthorizationId} voided.", orderId, authorizationId);
        return order;
    }

    // ---------------------------------------------------------------- refund

    public async Task<RefundOutcome> RefundAsync(string buyerId, int orderId, decimal? amount, string idempotencyKey,
        string? note, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 200)
            throw Validation("An idempotency key (1-200 characters) is required for refunds.");
        if (amount is not null && (amount <= 0m || decimal.Round(amount.Value, 2) != amount.Value))
            throw Validation("The refund amount must be positive with at most two decimals.");
        if (note is not null && note.Length > 255)
            throw Validation("The refund note may be at most 255 characters.");

        var order = await LoadOwnedOrderAsync(orderId, buyerId, cancellationToken);
        var payment = order.Payment;
        if (order.Status != OrderStatus.Fulfilled || payment?.CaptureId is null || payment.CapturedAmount is null)
            throw new PaymentException(PaymentErrorCode.InvalidState,
                $"Order {orderId} is {order.Status}; only fulfilled (captured) orders can be refunded.");

        var keyHash = OperationClaims.Hash(idempotencyKey);
        var scope = $"refunds:{orderId}";
        var claimKey = $"refund:{orderId}:{keyHash}";
        var captured = payment.CapturedAmount.Value;

        // Without an amount, refund whatever is still refundable (excluding this key's own earlier claim, if any).
        var requested = amount ?? captured - await RefundLedgerAsync(scope, payment, claimKey, cancellationToken);

        var claimResult = await _claims.ClaimOrResumeAsync(
            new OperationClaim(claimKey, scope, "refund", $"refund-{payment.CaptureId}-{keyHash}", Math.Max(requested, 0m), Now),
            Now, cancellationToken);
        var claim = claimResult.Claim;

        if (claimResult.Outcome != ClaimOutcome.Acquired && amount is not null && claim.Amount != amount)
            throw new PaymentException(PaymentErrorCode.IdempotencyKeyReused,
                "This idempotency key was already used for a refund of a different amount.");

        switch (claimResult.Outcome)
        {
            case ClaimOutcome.AlreadyCompleted:
                var existing = payment.Refunds.FirstOrDefault(r => r.ProviderRefundId == claim.ResultReference)
                    ?? throw new PaymentException(PaymentErrorCode.OperationInProgress, "The refund for this key is still being recorded.");
                return new RefundOutcome(order, existing, Created: false);
            case ClaimOutcome.Busy:
            case ClaimOutcome.HeldByOtherOperation:
                throw new PaymentException(PaymentErrorCode.OperationInProgress, "A refund with this idempotency key is already being processed.");
        }

        if (claimResult.Outcome == ClaimOutcome.Acquired && requested <= 0m)
        {
            await _claims.ReleaseAsync(claim, CancellationToken.None);
            throw new PaymentException(PaymentErrorCode.RefundExceedsCapturedAmount, $"Nothing is left to refund on order {orderId}.");
        }
        requested = claim.Amount!.Value;

        // The claim is in the ledger now, so two concurrent refunds can never both fit past the captured amount.
        var committed = await RefundLedgerAsync(scope, payment, excludeKey: null, cancellationToken);
        if (committed > captured)
        {
            if (claimResult.Outcome == ClaimOutcome.Acquired)
                await _claims.ReleaseAsync(claim, CancellationToken.None);
            var available = Math.Max(0m, captured - (committed - requested));
            throw new PaymentException(PaymentErrorCode.RefundExceedsCapturedAmount,
                $"A refund of {requested:0.00} {payment.Currency} exceeds the refundable balance of {available:0.00} {payment.Currency} on order {orderId}.");
        }

        RefundResult result;
        try
        {
            result = await _gateway.RefundAsync(payment.CaptureId, requested, payment.Currency, payment.InvoiceId!,
                claim.RequestId, note, cancellationToken);
        }
        catch (PaymentException ex) when (ex.Code == PaymentErrorCode.OutcomeUnknown)
        {
            await _claims.MarkUnknownAsync(claim, CancellationToken.None);
            throw;
        }
        catch (PaymentException)
        {
            await _claims.ReleaseAsync(claim, CancellationToken.None);
            throw;
        }

        var refund = payment.RecordRefund(result, keyHash, Now);
        await _orders.UpdateAsync(order, CancellationToken.None);
        await _claims.CompleteAsync(claim, result.RefundId, CancellationToken.None);
        _logger.LogInformation("Order {OrderId}: refund {RefundId} ({Status}) of {Amount} {Currency} on capture {CaptureId}.",
            orderId, result.RefundId, result.Status, result.Amount, result.Currency, payment.CaptureId);
        return new RefundOutcome(order, refund, Created: true);
    }

    /// <summary>
    /// Everything committed against the capture: completed refunds that returned money plus refunds in flight or of
    /// unknown outcome (they may have returned money).
    /// </summary>
    private async Task<decimal> RefundLedgerAsync(string scope, OrderPayment payment, string? excludeKey,
        CancellationToken cancellationToken)
    {
        var claims = await _claims.ListByScopeAsync(scope, cancellationToken);
        var total = 0m;
        foreach (var claim in claims.Where(c => c.Key != excludeKey))
        {
            if (claim.State == OperationClaimState.Completed)
            {
                var refund = payment.Refunds.FirstOrDefault(r => r.ProviderRefundId == claim.ResultReference);
                if (refund is not null && !refund.CountsAgainstBalance) continue;
                total += refund?.Amount ?? claim.Amount ?? 0m;
            }
            else
            {
                total += claim.Amount ?? 0m;
            }
        }
        return total;
    }

    // ---------------------------------------------------------------- helpers

    private async Task<Order> LoadOrderAsync(int orderId, CancellationToken cancellationToken) =>
        await _orders.FirstOrDefaultAsync(new OrderWithPaymentSpecification(orderId), cancellationToken)
        ?? throw new PaymentException(PaymentErrorCode.NotFound, $"Order {orderId} was not found.");

    /// <summary>An order that is not the caller's is reported exactly like one that does not exist.</summary>
    private async Task<Order> LoadOwnedOrderAsync(int orderId, string buyerId, CancellationToken cancellationToken)
    {
        var order = await _orders.FirstOrDefaultAsync(new OrderWithPaymentSpecification(orderId), cancellationToken);
        if (order is null || !string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal))
            throw new PaymentException(PaymentErrorCode.NotFound, $"Order {orderId} was not found.");
        return order;
    }

    private async Task TryVoidQuietlyAsync(string authorizationId)
    {
        try
        {
            await _gateway.VoidAsync(authorizationId, $"void-{authorizationId}", CancellationToken.None);
        }
        catch (PaymentException ex)
        {
            _logger.LogWarning("Releasing mismatched authorization {AuthorizationId} failed ({Code}, debug id {DebugId}); release it manually.",
                authorizationId, ex.Code, ex.ProviderDebugId ?? "n/a");
        }
    }

    private static PaymentException Validation(string message) => new(PaymentErrorCode.Validation, message);
}

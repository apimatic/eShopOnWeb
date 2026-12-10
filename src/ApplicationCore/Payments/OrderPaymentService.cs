using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Specifications;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public sealed record OrderLine(int CatalogItemId, int Quantity);

/// <summary>Pay with either a one-off card or one of the shopper's saved cards (exactly one).</summary>
public sealed record PaymentSourceRequest(CardDetails? Card, int? PaymentMethodId);

public sealed record RefundOutcome(Order Order, PaymentRefund Refund, bool Replayed);

/// <summary>
/// Orchestrates the money movement for an order: place → pay (authorize/hold) → fulfil (capture) or
/// cancel (void) → refund. Every provider write runs claim → provider call → record result, so a repeated
/// request never reaches PayPal twice, and a write whose outcome is unknown is resumed with the same
/// PayPal-Request-Id when the caller repeats it.
/// </summary>
public class OrderPaymentService
{
    /// <summary>PayPal honors an authorization's hold for this long; capturing later needs a reauthorization.</summary>
    public static readonly TimeSpan HonorPeriod = TimeSpan.FromDays(3);

    /// <summary>An authorization can be reauthorized up to this long after the original authorization.</summary>
    public static readonly TimeSpan ReauthorizationWindow = TimeSpan.FromDays(29);

    /// <summary>An in-progress claim older than this belongs to a request that died (well past the provider call budget).</summary>
    public static readonly TimeSpan ClaimStaleAfter = TimeSpan.FromMinutes(2);

    public const int MaxOrderLines = 100;
    public const int MaxQuantityPerLine = 1000;

    private const string PayKind = "pay";
    private const string CaptureKind = "capture";
    private const string VoidKind = "void";
    private const string RefundKind = "refund";
    private const string RefundSlotKind = "refund-slot";

    private readonly IRepository<Order> _orders;
    private readonly IRepository<CatalogItem> _catalogItems;
    private readonly IRepository<Buyer> _buyers;
    private readonly IPaymentOperationStore _claims;
    private readonly IPaymentGateway _gateway;
    private readonly IUriComposer _uriComposer;
    private readonly TimeProvider _time;
    private readonly IAppLogger<OrderPaymentService> _logger;

    public OrderPaymentService(
        IRepository<Order> orders,
        IRepository<CatalogItem> catalogItems,
        IRepository<Buyer> buyers,
        IPaymentOperationStore claims,
        IPaymentGateway gateway,
        IUriComposer uriComposer,
        TimeProvider time,
        IAppLogger<OrderPaymentService> logger)
    {
        _orders = orders;
        _catalogItems = catalogItems;
        _buyers = buyers;
        _claims = claims;
        _gateway = gateway;
        _uriComposer = uriComposer;
        _time = time;
        _logger = logger;
    }

    public static string PayClaimKey(int orderId) => $"pay:{orderId}";
    public static string SettleClaimKey(int orderId) => $"settle:{orderId}";
    public static string RefundClaimKey(int orderId, string idempotencyKey) => $"refund:{orderId}:{idempotencyKey}";
    public static string RefundSlotKey(int orderId, int sequence) => $"refund-slot:{orderId}:{sequence}";

    // ------------------------------------------------------------------ place

    public async Task<Order> PlaceOrderAsync(string buyerId, IReadOnlyCollection<OrderLine> lines, Address shipToAddress, CancellationToken cancellationToken)
    {
        if (lines is null || lines.Count == 0)
        {
            throw PaymentException.Invalid("An order needs at least one item.");
        }

        if (lines.Count > MaxOrderLines)
        {
            throw PaymentException.Invalid($"An order can have at most {MaxOrderLines} lines.");
        }

        if (lines.Any(l => l.Quantity < 1 || l.Quantity > MaxQuantityPerLine))
        {
            throw PaymentException.Invalid($"Each quantity must be between 1 and {MaxQuantityPerLine}.");
        }

        var merged = lines
            .GroupBy(l => l.CatalogItemId)
            .Select(g => new OrderLine(g.Key, g.Sum(l => l.Quantity)))
            .ToList();

        var ids = merged.Select(l => l.CatalogItemId).ToArray();
        var catalogItems = await _catalogItems.ListAsync(new CatalogItemsSpecification(ids), cancellationToken);
        var missing = ids.Except(catalogItems.Select(c => c.Id)).ToList();
        if (missing.Count > 0)
        {
            throw PaymentException.Invalid($"Unknown catalog item id(s): {string.Join(", ", missing)}.");
        }

        var items = merged.Select(line =>
        {
            var catalogItem = catalogItems.First(c => c.Id == line.CatalogItemId);
            var itemOrdered = new CatalogItemOrdered(catalogItem.Id, catalogItem.Name, _uriComposer.ComposePicUri(catalogItem.PictureUri));
            return new OrderItem(itemOrdered, catalogItem.Price, line.Quantity);
        }).ToList();

        var order = new Order(buyerId, shipToAddress, items);
        if (order.Total() <= 0m)
        {
            throw PaymentException.Invalid("The order total must be greater than zero.");
        }

        return await _orders.AddAsync(order, cancellationToken);
    }

    public Task<List<Order>> ListOrdersAsync(string buyerId, CancellationToken cancellationToken) =>
        _orders.ListAsync(new CustomerOrdersWithItemsSpecification(buyerId), cancellationToken);

    // ------------------------------------------------------------------ pay (authorize)

    public async Task<Order> PayAsync(string buyerId, int orderId, PaymentSourceRequest source, CancellationToken cancellationToken)
    {
        if ((source.Card is null) == (source.PaymentMethodId is null))
        {
            throw PaymentException.Invalid("Provide either card details or a saved paymentMethodId (exactly one).");
        }

        var order = await LoadOwnedOrderAsync(buyerId, orderId, cancellationToken);
        EnsureAwaitingPayment(order);

        string? vaultId = null;
        PaymentMethod? savedCard = null;
        if (source.PaymentMethodId is int paymentMethodId)
        {
            // A saved card is only usable by the shopper who saved it, and only while it is not removed.
            var buyer = await _buyers.FirstOrDefaultAsync(new BuyerWithPaymentMethodsSpecification(buyerId), cancellationToken);
            savedCard = buyer?.FindUsablePaymentMethod(paymentMethodId)
                ?? throw PaymentException.NotFound($"Saved payment method {paymentMethodId} was not found.");
            vaultId = savedCard.CardId;
        }

        var amount = PaymentAmounts.Create(order.Total(), _gateway.Currency);
        var now = _time.GetUtcNow();
        var candidate = new PaymentOperation(PayClaimKey(orderId), PayKind, PaymentAmounts.NewKey(), PaymentAmounts.NewKey(), now)
            .WithReference($"eshop-{orderId}-{PaymentAmounts.NewKey()[..12]}")
            .WithAmount(amount.Value);

        var claim = await _claims.ClaimAsync(candidate, ClaimStaleAfter, cancellationToken);
        var operation = claim.Operation;
        if (operation.Kind != PayKind)
        {
            throw PaymentException.Conflict($"Order {orderId} was cancelled; it can no longer be paid.");
        }

        switch (claim.Outcome)
        {
            case ClaimOutcome.AlreadySucceeded:
                throw PaymentException.Conflict($"Order {orderId} has already been paid.");
            case ClaimOutcome.InProgress:
                throw PaymentException.Conflict($"A payment for order {orderId} is already in progress.");
        }

        if (claim.Outcome == ClaimOutcome.Resumed && operation.Amount is decimal claimedAmount && !PaymentAmounts.SameAmount(claimedAmount, amount.Value))
        {
            throw PaymentException.Conflict($"An earlier payment attempt for order {orderId} has an unconfirmed outcome for a different amount.");
        }

        AuthorizationResult result;
        try
        {
            result = await _gateway.AuthorizeAsync(
                new AuthorizePaymentCommand(
                    orderId,
                    amount,
                    operation.Reference!,
                    $"eShopOnWeb order {orderId}",
                    source.Card,
                    vaultId,
                    operation.ProviderRequestId,
                    operation.SecondaryProviderRequestId!),
                cancellationToken);
        }
        catch (Exception ex) when (IsUnknownOutcome(ex))
        {
            await MarkUnknownAsync(operation);
            throw;
        }
        catch
        {
            await ReleaseQuietlyAsync(operation);
            throw;
        }

        var authorization = result.Authorization;
        if (IsStatus(authorization.Status, PaymentStatuses.Authorization.Denied)
            || IsStatus(authorization.Status, PaymentStatuses.Authorization.Voided))
        {
            await ReleaseQuietlyAsync(operation);
            throw new PaymentException(PaymentErrorKind.Declined,
                $"The payment for order {orderId} was declined (authorization status {authorization.Status}{Reason(authorization.StatusReason)}).");
        }

        if (!PaymentAmounts.SameAmount(authorization.Amount, amount.Value)
            || !string.Equals(authorization.Currency ?? amount.Currency, amount.Currency, StringComparison.OrdinalIgnoreCase))
        {
            // The hold must equal the order total to the cent; release a mismatching hold instead of keeping it.
            _logger.LogWarning("PayPal authorization {AuthorizationId} for order {OrderId} holds {Amount} {Currency}, expected {Expected} {ExpectedCurrency}; voiding it.",
                authorization.Id, orderId, authorization.Amount?.ToString() ?? "(none)", authorization.Currency ?? "(none)", amount.Value, amount.Currency);
            await VoidQuietlyAsync(authorization.Id);
            await ReleaseQuietlyAsync(operation);
            throw new PaymentException(PaymentErrorKind.ProviderRejected,
                $"PayPal authorized an amount different from the order total for order {orderId}; the authorization was voided.");
        }

        var payment = new OrderPayment(
            result.ProviderOrderId,
            operation.Reference!,
            amount.Currency,
            amount.Value,
            authorization.Id,
            authorization.Status,
            authorization.CreatedAt ?? now,
            authorization.ExpiresAt,
            savedCard?.Id,
            result.CardBrand ?? savedCard?.Brand,
            result.CardLastDigits ?? savedCard?.Last4);

        order.MarkPaymentAuthorized(payment);
        await _orders.UpdateAsync(order, cancellationToken);
        operation.MarkSucceeded(authorization.Id, _time.GetUtcNow());
        await _claims.SaveAsync(operation, CancellationToken.None);

        _logger.LogInformation("Order {OrderId} authorized: PayPal order {PayPalOrderId}, authorization {AuthorizationId} ({Status}) for {Amount} {Currency}.",
            orderId, result.ProviderOrderId, authorization.Id, authorization.Status, amount.Value, amount.Currency);
        return order;
    }

    // ------------------------------------------------------------------ fulfil (capture)

    public async Task<Order> FulfilAsync(int orderId, CancellationToken cancellationToken)
    {
        var order = await LoadOrderAsync(orderId, cancellationToken);
        switch (order.Status)
        {
            case OrderStatus.Fulfilled:
                return order; // already captured: repeating fulfil changes nothing
            case OrderStatus.Cancelled:
                throw PaymentException.Conflict($"Order {orderId} was cancelled and cannot be fulfilled.");
            case OrderStatus.AwaitingPayment:
                throw PaymentException.Conflict($"Order {orderId} has not been paid yet; it cannot be fulfilled.");
        }

        var payment = order.Payment!;
        var now = _time.GetUtcNow();
        var claim = await _claims.ClaimAsync(
            new PaymentOperation(SettleClaimKey(orderId), CaptureKind, PaymentAmounts.NewKey(), PaymentAmounts.NewKey(), now),
            ClaimStaleAfter, cancellationToken);
        var operation = EnsureSettleClaim(claim, orderId, CaptureKind);

        var amount = new PaymentAmount(payment.AuthorizedAmount, payment.Currency);
        try
        {
            // 1. Is the hold still usable? Refresh it from PayPal rather than trusting what we stored.
            var current = await _gateway.GetAuthorizationAsync(payment.AuthorizationId, cancellationToken);
            payment.UpdateAuthorizationStatus(current.Status, current.ExpiresAt);

            if (IsTerminalAuthorization(current.Status))
            {
                throw await NotRenewableAsync(order, operation, current.Status,
                    $"PayPal reports authorization {current.Id} as {current.Status}{Reason(current.StatusReason)}", null, cancellationToken);
            }

            now = _time.GetUtcNow();
            var isStale = now >= payment.HonorPeriodStartedAt + HonorPeriod
                && !IsStatus(current.Status, PaymentStatuses.Authorization.Captured);

            if (isStale)
            {
                var expired = now >= payment.AuthorizedAt + ReauthorizationWindow
                    || (current.ExpiresAt is DateTimeOffset expiresAt && now >= expiresAt);
                if (expired)
                {
                    payment.UpdateAuthorizationStatus(PaymentStatuses.Authorization.Expired, null);
                    throw await NotRenewableAsync(order, operation, PaymentStatuses.Authorization.Expired,
                        $"authorization {payment.AuthorizationId} (placed {payment.AuthorizedAt:u}) is past PayPal's reauthorization window", null, cancellationToken);
                }

                // 2. Renew the stale hold before taking the money.
                try
                {
                    var renewed = await _gateway.ReauthorizeAsync(payment.AuthorizationId, amount, operation.SecondaryProviderRequestId!, cancellationToken);
                    _logger.LogInformation("Order {OrderId}: authorization {OldAuthorizationId} reauthorized as {AuthorizationId} ({Status}).",
                        orderId, payment.AuthorizationId, renewed.Id, renewed.Status);
                    payment.RecordReauthorization(renewed.Id, renewed.Status, renewed.CreatedAt ?? now, renewed.ExpiresAt);
                    await _orders.UpdateAsync(order, cancellationToken);
                }
                catch (PaymentException renewalFailure) when (renewalFailure.Kind is PaymentErrorKind.ProviderRejected or PaymentErrorKind.Declined)
                {
                    // PayPal refused to renew. The original hold may still be capturable until it expires; try it once.
                    _logger.LogWarning("Order {OrderId}: PayPal refused to reauthorize {AuthorizationId} ({Issue}, debug_id {DebugId}); attempting to capture the original authorization.",
                        orderId, payment.AuthorizationId, renewalFailure.ProviderIssue ?? renewalFailure.ProviderErrorName ?? "no issue", renewalFailure.ProviderDebugId ?? "n/a");
                    try
                    {
                        return await CaptureAndRecordAsync(order, operation, amount, cancellationToken);
                    }
                    catch (PaymentException captureFailure) when (captureFailure.Kind is PaymentErrorKind.ProviderRejected or PaymentErrorKind.Declined)
                    {
                        throw await NotRenewableAsync(order, operation, null,
                            $"PayPal refused to renew stale authorization {payment.AuthorizationId} ({Describe(renewalFailure)}) and to capture it ({Describe(captureFailure)})",
                            renewalFailure, cancellationToken);
                    }
                }
            }

            // 3. Take the money.
            return await CaptureAndRecordAsync(order, operation, amount, cancellationToken);
        }
        catch (Exception ex) when (IsUnknownOutcome(ex))
        {
            await _orders.UpdateAsync(order, CancellationToken.None);
            await MarkUnknownAsync(operation);
            throw;
        }
        catch (PaymentException ex) when (ex.Kind == PaymentErrorKind.AuthorizationNotRenewable)
        {
            throw; // claims already handled
        }
        catch
        {
            await ReleaseQuietlyAsync(operation);
            throw;
        }
    }

    private async Task<Order> CaptureAndRecordAsync(Order order, PaymentOperation operation, PaymentAmount amount, CancellationToken cancellationToken)
    {
        var payment = order.Payment!;
        var capture = await _gateway.CaptureAsync(payment.AuthorizationId, amount, operation.ProviderRequestId, cancellationToken);

        if (IsStatus(capture.Status, PaymentStatuses.Capture.Declined) || IsStatus(capture.Status, PaymentStatuses.Capture.Failed))
        {
            throw new PaymentException(PaymentErrorKind.Declined,
                $"PayPal {capture.Status.ToLowerInvariant()} the capture of order {order.Id} (capture {capture.Id}{Reason(capture.StatusReason)}). No money was taken.");
        }

        var now = _time.GetUtcNow();
        payment.RecordCapture(capture.Id, capture.Status, capture.GrossAmount, capture.ProviderFee, capture.NetAmount, capture.CreatedAt ?? now);
        order.MarkFulfilled(now);
        await _orders.UpdateAsync(order, cancellationToken);
        operation.MarkSucceeded(capture.Id, now);
        await _claims.SaveAsync(operation, CancellationToken.None);

        _logger.LogInformation("Order {OrderId} fulfilled: capture {CaptureId} ({Status}) gross {Gross} fee {Fee} net {Net} {Currency}.",
            order.Id, capture.Id, capture.Status, capture.GrossAmount, capture.ProviderFee?.ToString() ?? "n/a", capture.NetAmount?.ToString() ?? "n/a", capture.Currency);
        return order;
    }

    /// <summary>
    /// The hold cannot be used for this fulfilment. When the authorization is dead, the order goes back to
    /// awaiting payment (and its pay claim is dropped) so the shopper can pay again; otherwise it stays
    /// authorized so the operator can cancel it.
    /// </summary>
    private async Task<PaymentException> NotRenewableAsync(Order order, PaymentOperation settleClaim, string? terminalStatus, string detail, PaymentException? providerFailure, CancellationToken cancellationToken)
    {
        var payment = order.Payment!;
        string guidance;
        if (terminalStatus is not null)
        {
            order.ReturnToAwaitingPayment();
            await _orders.UpdateAsync(order, cancellationToken);
            await _claims.ReleaseAsync(new PaymentOperation(PayClaimKey(order.Id), PayKind, "released", null, _time.GetUtcNow()), CancellationToken.None);
            guidance = $"No money was taken. Order {order.Id} is back to awaiting payment: ask the shopper to pay for it again (POST /api/orders/{order.Id}/pay), then fulfil it.";
        }
        else
        {
            await _orders.UpdateAsync(order, cancellationToken);
            guidance = payment.AuthorizationExpiresAt is DateTimeOffset expires
                ? $"No money was taken. The hold stays in place until {expires:u}: cancel order {order.Id} to release it and ask the shopper to pay again."
                : $"No money was taken. Cancel order {order.Id} to release the hold and ask the shopper to pay again.";
        }

        await ReleaseQuietlyAsync(settleClaim);
        _logger.LogWarning("Order {OrderId} cannot be fulfilled: {Detail}.", order.Id, detail);
        return new PaymentException(PaymentErrorKind.AuthorizationNotRenewable,
            $"Order {order.Id} cannot be fulfilled: the payment hold is stale and could not be renewed — {detail}. {guidance}", providerFailure)
        {
            ProviderDebugId = providerFailure?.ProviderDebugId,
            ProviderIssue = providerFailure?.ProviderIssue,
            ProviderErrorName = providerFailure?.ProviderErrorName,
            ProviderStatusCode = providerFailure?.ProviderStatusCode,
        };
    }

    // ------------------------------------------------------------------ cancel (void)

    public async Task<Order> CancelAsync(int orderId, CancellationToken cancellationToken)
    {
        var order = await LoadOrderAsync(orderId, cancellationToken);
        switch (order.Status)
        {
            case OrderStatus.Cancelled:
                return order;
            case OrderStatus.Fulfilled:
                throw PaymentException.Conflict($"Order {orderId} is already fulfilled (money captured); refund it instead of cancelling.");
            case OrderStatus.AwaitingPayment:
                return await CancelUnpaidAsync(order, cancellationToken);
        }

        var payment = order.Payment!;
        var claim = await _claims.ClaimAsync(
            new PaymentOperation(SettleClaimKey(orderId), VoidKind, PaymentAmounts.NewKey(), null, _time.GetUtcNow()),
            ClaimStaleAfter, cancellationToken);
        var operation = EnsureSettleClaim(claim, orderId, VoidKind);

        AuthorizationSnapshot voided;
        try
        {
            voided = await _gateway.VoidAsync(payment.AuthorizationId, operation.ProviderRequestId, cancellationToken);
        }
        catch (Exception ex) when (IsUnknownOutcome(ex))
        {
            await MarkUnknownAsync(operation);
            throw;
        }
        catch (PaymentException rejected) when (rejected.Kind is PaymentErrorKind.ProviderRejected)
        {
            // Rejected: maybe because the hold is already gone. Settle from what PayPal holds.
            AuthorizationSnapshot current;
            try
            {
                current = await _gateway.GetAuthorizationAsync(payment.AuthorizationId, cancellationToken);
            }
            catch
            {
                await ReleaseQuietlyAsync(operation);
                throw rejected;
            }

            if (!IsTerminalAuthorization(current.Status))
            {
                await ReleaseQuietlyAsync(operation);
                throw;
            }

            voided = current;
        }
        catch
        {
            await ReleaseQuietlyAsync(operation);
            throw;
        }

        var now = _time.GetUtcNow();
        payment.RecordVoid(voided.Status, now);
        order.MarkCancelled(now);
        await _orders.UpdateAsync(order, cancellationToken);
        operation.MarkSucceeded(voided.Id, now);
        await _claims.SaveAsync(operation, CancellationToken.None);
        _logger.LogInformation("Order {OrderId} cancelled: authorization {AuthorizationId} is {Status}; the hold is released.", orderId, voided.Id, voided.Status);
        return order;
    }

    private async Task<Order> CancelUnpaidAsync(Order order, CancellationToken cancellationToken)
    {
        // Take the pay claim so a concurrent payment cannot authorize a cancelled order.
        var claim = await _claims.ClaimAsync(
            new PaymentOperation(PayClaimKey(order.Id), VoidKind, PaymentAmounts.NewKey(), null, _time.GetUtcNow()),
            ClaimStaleAfter, cancellationToken);
        if (claim.Operation.Kind == PayKind)
        {
            if (claim.Outcome == ClaimOutcome.Resumed)
            {
                // Put an unconfirmed payment back the way we found it: the shopper must repeat the pay request to settle it.
                await MarkUnknownAsync(claim.Operation);
            }

            throw PaymentException.Conflict($"A payment for order {order.Id} is in progress, unconfirmed or complete; settle it before cancelling.");
        }

        switch (claim.Outcome)
        {
            case ClaimOutcome.InProgress:
                throw PaymentException.Conflict($"Order {order.Id} is already being cancelled.");
            case ClaimOutcome.AlreadySucceeded:
                return order;
        }

        var now = _time.GetUtcNow();
        order.MarkCancelled(now);
        await _orders.UpdateAsync(order, cancellationToken);
        claim.Operation.MarkSucceeded(null, now);
        await _claims.SaveAsync(claim.Operation, CancellationToken.None);
        return order;
    }

    // ------------------------------------------------------------------ refund

    public async Task<RefundOutcome> RefundAsync(string buyerId, int orderId, decimal? requestedAmount, string idempotencyKey, CancellationToken cancellationToken)
    {
        ValidateIdempotencyKey(idempotencyKey);
        var order = await LoadOwnedOrderAsync(buyerId, orderId, cancellationToken);
        var payment = order.Payment;

        var previous = payment?.FindRefund(idempotencyKey);
        if (previous is not null)
        {
            if (requestedAmount is decimal again && !PaymentAmounts.SameAmount(previous.Amount, again))
            {
                throw PaymentException.Conflict($"Idempotency key '{idempotencyKey}' was already used for a refund of {previous.Amount} {previous.Currency}.");
            }

            return new RefundOutcome(order, previous, Replayed: true);
        }

        if (order.Status != OrderStatus.Fulfilled || payment?.CaptureId is null)
        {
            throw PaymentException.Conflict($"Order {orderId} has no captured payment to refund; only fulfilled orders can be refunded.");
        }

        var amountValue = requestedAmount ?? payment.RefundableAmount;
        if (amountValue <= 0m)
        {
            throw PaymentException.Conflict($"Order {orderId} has nothing left to refund.");
        }

        var amount = PaymentAmounts.Create(amountValue, payment.Currency);
        var now = _time.GetUtcNow();
        var claim = await _claims.ClaimAsync(
            new PaymentOperation(RefundClaimKey(orderId, idempotencyKey), RefundKind, PaymentAmounts.NewKey(), null, now).WithAmount(amount.Value),
            ClaimStaleAfter, cancellationToken);

        switch (claim.Outcome)
        {
            case ClaimOutcome.AlreadySucceeded:
                throw PaymentException.Conflict($"The refund under idempotency key '{idempotencyKey}' just completed; fetch the order to see it.");
            case ClaimOutcome.InProgress:
                throw PaymentException.Conflict($"The refund under idempotency key '{idempotencyKey}' is already in progress.");
        }

        var operation = claim.Operation;
        if (claim.Outcome == ClaimOutcome.Resumed)
        {
            if (requestedAmount is decimal resumedAmount && !PaymentAmounts.SameAmount(operation.Amount, resumedAmount))
            {
                await MarkUnknownAsync(operation);
                throw PaymentException.Conflict($"Idempotency key '{idempotencyKey}' belongs to an unconfirmed refund of {operation.Amount} {payment.Currency}; repeat it with the same amount.");
            }

            amount = new PaymentAmount(operation.Amount ?? amount.Value, payment.Currency);
        }

        // One refund at a time per order: a sequence slot makes two concurrent refunds of the same capture
        // collide in the store, so both cannot pass the remaining-amount check below.
        PaymentOperation? slot = null;
        if (operation.Reference is null)
        {
            var slotClaim = await _claims.ClaimAsync(
                new PaymentOperation(RefundSlotKey(orderId, payment.Refunds.Count + 1), RefundSlotKind, operation.ProviderRequestId, null, now),
                TimeSpan.MaxValue, cancellationToken);
            if (slotClaim.Outcome != ClaimOutcome.Acquired)
            {
                await ReleaseQuietlyAsync(operation);
                throw PaymentException.Conflict($"Another refund of order {orderId} is being processed or is unconfirmed; retry once it has settled.");
            }

            slot = slotClaim.Operation;
            operation.WithReference(slot.Key);
            await _claims.SaveAsync(operation, cancellationToken);
        }

        if (amount.Value > payment.RefundableAmount)
        {
            await ReleaseQuietlyAsync(slot ?? SlotOf(operation));
            await ReleaseQuietlyAsync(operation);
            throw PaymentException.Invalid(
                $"Refund of {amount.Value} {payment.Currency} exceeds what is still refundable on order {orderId} ({payment.RefundableAmount} of {payment.CapturedAmount} captured).");
        }

        RefundResult refund;
        try
        {
            refund = await _gateway.RefundAsync(payment.CaptureId, amount, orderId.ToString(System.Globalization.CultureInfo.InvariantCulture), operation.ProviderRequestId, cancellationToken);
        }
        catch (Exception ex) when (IsUnknownOutcome(ex))
        {
            await MarkUnknownAsync(operation);
            throw;
        }
        catch
        {
            await ReleaseQuietlyAsync(slot ?? SlotOf(operation));
            await ReleaseQuietlyAsync(operation);
            throw;
        }

        now = _time.GetUtcNow();
        var recorded = payment.RecordRefund(refund.Id, idempotencyKey, refund.Amount > 0 ? refund.Amount : amount.Value, refund.Status, refund.CreatedAt ?? now);
        await RefreshCaptureStatusQuietlyAsync(payment, cancellationToken);
        await _orders.UpdateAsync(order, cancellationToken);
        operation.MarkSucceeded(refund.Id, now);
        await _claims.SaveAsync(operation, CancellationToken.None);

        _logger.LogInformation("Order {OrderId}: refund {RefundId} ({Status}) of {Amount} {Currency} against capture {CaptureId}.",
            orderId, refund.Id, refund.Status, recorded.Amount, recorded.Currency, payment.CaptureId);
        return new RefundOutcome(order, recorded, Replayed: false);
    }

    private PaymentOperation SlotOf(PaymentOperation refundClaim) =>
        new(refundClaim.Reference ?? "none", RefundSlotKind, refundClaim.ProviderRequestId, null, _time.GetUtcNow());

    private async Task RefreshCaptureStatusQuietlyAsync(OrderPayment payment, CancellationToken cancellationToken)
    {
        try
        {
            var capture = await _gateway.GetCaptureAsync(payment.CaptureId!, cancellationToken);
            payment.UpdateCaptureStatus(capture.Status);
        }
        catch (Exception ex) when (ex is PaymentException or OperationCanceledException)
        {
            _logger.LogWarning("Could not refresh capture {CaptureId} status after a refund: {Reason}", payment.CaptureId!, ex.Message);
        }
    }

    // ------------------------------------------------------------------ helpers

    private async Task<Order> LoadOrderAsync(int orderId, CancellationToken cancellationToken) =>
        await _orders.FirstOrDefaultAsync(new OrderWithItemsByIdSpec(orderId), cancellationToken)
        ?? throw PaymentException.NotFound($"Order {orderId} was not found.");

    private async Task<Order> LoadOwnedOrderAsync(string buyerId, int orderId, CancellationToken cancellationToken)
    {
        var order = await _orders.FirstOrDefaultAsync(new OrderWithItemsByIdSpec(orderId), cancellationToken);
        // Another shopper's order is indistinguishable from a missing one.
        if (order is null || !string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal))
        {
            throw PaymentException.NotFound($"Order {orderId} was not found.");
        }

        return order;
    }

    private static void EnsureAwaitingPayment(Order order)
    {
        switch (order.Status)
        {
            case OrderStatus.PaymentAuthorized:
            case OrderStatus.Fulfilled:
                throw PaymentException.Conflict($"Order {order.Id} has already been paid.");
            case OrderStatus.Cancelled:
                throw PaymentException.Conflict($"Order {order.Id} was cancelled and cannot be paid.");
        }
    }

    private static PaymentOperation EnsureSettleClaim(ClaimResult claim, int orderId, string kind)
    {
        var action = kind == CaptureKind ? "fulfilled" : "cancelled";
        switch (claim.Outcome)
        {
            case ClaimOutcome.InProgress:
                throw PaymentException.Conflict($"Order {orderId} is already being {(claim.Operation.Kind == CaptureKind ? "fulfilled" : "cancelled")}.");
            case ClaimOutcome.AlreadySucceeded:
                throw PaymentException.Conflict($"Order {orderId} has already been {(claim.Operation.Kind == CaptureKind ? "fulfilled" : "cancelled")}.");
        }

        if (claim.Operation.Kind != kind)
        {
            throw PaymentException.Conflict(
                $"Order {orderId} cannot be {action}: an earlier {(claim.Operation.Kind == CaptureKind ? "fulfilment" : "cancellation")} has an unconfirmed outcome. Repeat that request to settle it.");
        }

        return claim.Operation;
    }

    private static void ValidateIdempotencyKey(string idempotencyKey)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 64
            || !idempotencyKey.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':'))
        {
            throw PaymentException.Invalid("An idempotency key (1-64 characters: letters, digits, '-', '_', '.', ':') is required for a refund.");
        }
    }

    private static bool IsTerminalAuthorization(string status) =>
        IsStatus(status, PaymentStatuses.Authorization.Voided)
        || IsStatus(status, PaymentStatuses.Authorization.Denied)
        || IsStatus(status, PaymentStatuses.Authorization.Expired);

    private static bool IsStatus(string? actual, string expected) => string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);

    private static bool IsUnknownOutcome(Exception ex) =>
        ex is PaymentException { Kind: PaymentErrorKind.OutcomeUnknown } or OperationCanceledException;

    private static string Reason(string? reason) => string.IsNullOrEmpty(reason) ? string.Empty : $", reason {reason}";

    private static string Describe(PaymentException ex) =>
        $"{ex.ProviderIssue ?? ex.ProviderErrorName ?? ex.Kind.ToString()}{(ex.ProviderDebugId is null ? string.Empty : $", PayPal debug_id {ex.ProviderDebugId}")}";

    private async Task MarkUnknownAsync(PaymentOperation operation)
    {
        operation.MarkUnknown(_time.GetUtcNow());
        await _claims.SaveAsync(operation, CancellationToken.None);
    }

    private async Task ReleaseQuietlyAsync(PaymentOperation operation)
    {
        try
        {
            await _claims.ReleaseAsync(operation, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Could not release payment claim {Key}: {Reason}", operation.Key, ex.Message);
        }
    }

    private async Task VoidQuietlyAsync(string authorizationId)
    {
        try
        {
            await _gateway.VoidAsync(authorizationId, PaymentAmounts.NewKey(), CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Could not void authorization {AuthorizationId}: {Reason}", authorizationId, ex.Message);
        }
    }
}

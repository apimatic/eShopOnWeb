using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Specifications;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public sealed record OrderLine(int CatalogItemId, int Quantity);

/// <summary>
/// Places orders and moves their money: authorize (hold) at payment, capture at fulfilment, void on cancel,
/// refund after fulfilment.
///
/// Every money-moving operation follows one order — claim → PayPal call → record the result:
/// the claim (<see cref="IOperationClaimStore"/>) is a primary-key row in the app's own store, so a
/// double-click or a second instance is refused before it reaches PayPal; each PayPal write carries a
/// PayPal-Request-Id derived from the claim, so replaying an operation whose outcome was unknown settles
/// it instead of moving money twice.
/// </summary>
public class OrderPaymentService
{
    /// <summary>
    /// PayPal honours an authorization for 3 days; after that it can be reauthorized within its validity
    /// period (PayPal Server SDK, Payments.ReauthorizePayment remarks).
    /// </summary>
    public static readonly TimeSpan AuthorizationHonorPeriod = TimeSpan.FromDays(3);

    private const int MaxLinesPerOrder = 100;
    private const int MaxUnitsPerLine = 1000;
    private static readonly Regex IdempotencyKeyPattern = new("^[A-Za-z0-9_.:-]{1,64}$", RegexOptions.Compiled);

    private readonly IRepository<Order> _orders;
    private readonly IReadRepository<CatalogItem> _catalog;
    private readonly IRepository<Buyer> _buyers;
    private readonly IOperationClaimStore _claims;
    private readonly IPaymentGateway _gateway;
    private readonly IPaymentSettings _settings;
    private readonly IUriComposer _uriComposer;
    private readonly TimeProvider _time;
    private readonly IAppLogger<OrderPaymentService> _logger;

    public OrderPaymentService(IRepository<Order> orders, IReadRepository<CatalogItem> catalog, IRepository<Buyer> buyers,
        IOperationClaimStore claims, IPaymentGateway gateway, IPaymentSettings settings, IUriComposer uriComposer,
        TimeProvider time, IAppLogger<OrderPaymentService> logger)
    {
        _orders = orders;
        _catalog = catalog;
        _buyers = buyers;
        _claims = claims;
        _gateway = gateway;
        _settings = settings;
        _uriComposer = uriComposer;
        _time = time;
        _logger = logger;
    }

    public string Currency => _settings.Currency;

    // ---------------------------------------------------------------- orders

    public async Task<Order> CreateOrderAsync(string buyerId, IReadOnlyList<OrderLine> lines, Address? shipTo, CancellationToken ct)
    {
        if (lines is null || lines.Count == 0)
            throw new PaymentValidationException("An order needs at least one item.");
        if (lines.Count > MaxLinesPerOrder)
            throw new PaymentValidationException($"An order can have at most {MaxLinesPerOrder} lines.");
        if (lines.Any(l => l.Quantity < 1 || l.Quantity > MaxUnitsPerLine))
            throw new PaymentValidationException($"Each quantity must be between 1 and {MaxUnitsPerLine}.");

        var grouped = lines.GroupBy(l => l.CatalogItemId).Select(g => new OrderLine(g.Key, g.Sum(l => l.Quantity))).ToList();
        var ids = grouped.Select(l => l.CatalogItemId).ToArray();
        var catalogItems = await _catalog.ListAsync(new CatalogItemsSpecification(ids), ct);
        var unknown = ids.Except(catalogItems.Select(c => c.Id)).ToList();
        if (unknown.Count > 0)
            throw new PaymentValidationException($"Unknown catalog item id(s): {string.Join(", ", unknown)}.");

        var items = grouped.Select(line =>
        {
            var catalogItem = catalogItems.First(c => c.Id == line.CatalogItemId);
            var itemOrdered = new CatalogItemOrdered(catalogItem.Id, catalogItem.Name, _uriComposer.ComposePicUri(catalogItem.PictureUri));
            return new OrderItem(itemOrdered, catalogItem.Price, line.Quantity);
        }).ToList();

        var order = new Order(buyerId, shipTo ?? new Address(string.Empty, string.Empty, string.Empty, string.Empty, string.Empty), items);
        if (order.Total() <= 0m)
            throw new PaymentValidationException("The order total must be greater than zero.");
        if (!MoneyFormat.IsRepresentable(order.Total(), Currency))
            throw new PaymentValidationException($"The order total cannot be expressed exactly in {Currency}.");

        await _orders.AddAsync(order, ct);
        _logger.LogInformation("Order {OrderId} placed via API for {Total} {Currency}", order.Id, order.Total(), Currency);
        return order;
    }

    public Task<List<Order>> GetOrdersForBuyerAsync(string buyerId, CancellationToken ct) =>
        _orders.ListAsync(new BuyerOrdersWithPaymentSpec(buyerId), ct);

    // ---------------------------------------------------------------- pay (authorize)

    public async Task<PaymentActionResult> PayAsync(string buyerId, int orderId, CardDetails? card, int? paymentMethodId, CancellationToken ct)
    {
        if ((card is null) == (paymentMethodId is null))
            throw new PaymentValidationException("Provide either 'card' or 'paymentMethodId' (exactly one).");
        if (card is not null) CardValidation.Validate(card, _time.GetUtcNow());

        var order = await LoadOrderAsync(orderId, buyerId, ct);
        if (order.Status == OrderStatus.Cancelled)
            throw new PaymentConflictException($"Order {orderId} is cancelled and cannot be paid.");

        var payment = order.Payment;
        if (order.Status is OrderStatus.PaymentAuthorized or OrderStatus.Fulfilled
            && payment is not null && payment.UnsettledOperation == UnsettledPaymentOperation.None)
        {
            return new PaymentActionResult(order, PaymentActionOutcome.AlreadyDone, "This order is already paid; no new authorization was made.");
        }

        string? vaultId = null;
        if (paymentMethodId is not null)
        {
            var buyer = await _buyers.FirstOrDefaultAsync(new BuyerWithPaymentMethodsSpec(buyerId), ct);
            var method = buyer?.FindActive(paymentMethodId.Value)
                ?? throw new PaymentNotFoundException($"Saved card {paymentMethodId} was not found.");
            vaultId = method.CardId;
        }

        var total = order.Total();
        if (total <= 0m || !MoneyFormat.IsRepresentable(total, Currency))
            throw new PaymentValidationException($"The order total {total} cannot be charged in {Currency}.");

        var now = _time.GetUtcNow();
        // Resume the current attempt when its outcome is unknown; otherwise start a new one.
        var resume = payment is not null && payment.Status == PaymentStatus.Authorizing;
        if (payment is not null && !resume && !payment.CanStartNewAttempt)
            throw new PaymentConflictException($"Order {orderId} cannot be paid in payment state {payment.Status}.");

        var attempt = resume ? payment!.AttemptCount : (payment?.AttemptCount ?? 0) + 1;
        var claimKey = $"pay:{orderId}:{attempt}";
        var claim = await _claims.TryAcquireAsync(claimKey, ct);
        switch (claim.Acquisition)
        {
            case ClaimAcquisition.Busy:
                throw new PaymentConflictException($"A payment for order {orderId} is already being processed.");
            case ClaimAcquisition.Completed:
                return new PaymentActionResult(order, PaymentActionOutcome.AlreadyDone, "This payment attempt was already processed.");
        }

        if (!resume)
        {
            payment = order.EnsurePayment(Currency, now);
            payment.StartAttempt(total, paymentMethodId, $"ESHOP-{orderId}", now);
            await _orders.SaveChangesAsync(ct);
        }
        else if (claim.Acquisition == ClaimAcquisition.Acquired)
        {
            // The attempt row exists but its claim was lost; the deterministic request ids keep the replay safe.
            _logger.LogWarning("Resuming payment attempt {Attempt} of order {OrderId} without a prior claim", attempt, orderId);
        }

        var p = payment!;
        var request = new GatewayAuthorizeRequest(
            RequestIdPrefix: $"pay-{p.InvoiceId}",
            Amount: p.Amount,
            Currency: p.Currency,
            InvoiceId: p.InvoiceId!,
            CustomId: orderId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            Card: card,
            VaultId: vaultId,
            ExistingPayPalOrderId: resume ? p.PayPalOrderId : null);

        GatewayAuthorizeResult result;
        try
        {
            // A write: not tied to the caller's connection, so a disconnect cannot cut it half way.
            result = await _gateway.AuthorizeAsync(request, CancellationToken.None);
        }
        catch (PaymentOutcomeUnknownException ex)
        {
            if (ex.KnownPayPalOrderId is not null) p.RecordPayPalOrder(ex.KnownPayPalOrderId, null, _time.GetUtcNow());
            p.MarkUnsettled(UnsettledPaymentOperation.Authorize,
                "PayPal did not confirm whether the hold was placed. Repeat the payment request to settle it; the shopper will not be charged twice.",
                _time.GetUtcNow());
            await _orders.SaveChangesAsync(CancellationToken.None);
            await _claims.MarkUnknownAsync(claimKey, CancellationToken.None);
            _logger.LogWarning("Authorization outcome unknown for order {OrderId}, attempt {Attempt}", orderId, attempt);
            return new PaymentActionResult(order, PaymentActionOutcome.OutcomeUnknown, p.FailureReason);
        }
        catch (PaymentGatewayException ex) when (ex.Kind is PaymentGatewayErrorKind.Rejected or PaymentGatewayErrorKind.NotFound)
        {
            p.MarkAuthorizationOutcome(PaymentStatus.Declined, $"PayPal declined the payment: {ex.Message}", ex.DebugId, _time.GetUtcNow());
            await _orders.SaveChangesAsync(CancellationToken.None);
            await _claims.CompleteAsync(claimKey, null, CancellationToken.None);
            _logger.LogWarning("Payment for order {OrderId} declined by PayPal (debug id {DebugId})", orderId, ex.DebugId ?? "n/a");
            return new PaymentActionResult(order, PaymentActionOutcome.Declined, p.FailureReason);
        }
        catch (PaymentGatewayException ex)
        {
            p.MarkAuthorizationOutcome(PaymentStatus.Failed, ex.Message, ex.DebugId, _time.GetUtcNow());
            await _orders.SaveChangesAsync(CancellationToken.None);
            await _claims.CompleteAsync(claimKey, null, CancellationToken.None);
            throw;
        }

        now = _time.GetUtcNow();
        p.RecordPayPalOrder(result.PayPalOrderId, result.PayPalOrderStatus, now);
        p.RecordCard(result.CardBrand, result.CardLastDigits ?? card?.LastDigits);
        if (vaultId is not null && (p.CardBrand is null || p.CardLastDigits is null))
        {
            var buyer = await _buyers.FirstOrDefaultAsync(new BuyerWithPaymentMethodsSpec(buyerId), CancellationToken.None);
            var method = buyer?.Find(paymentMethodId!.Value);
            p.RecordCard(method?.CardBrand, method?.Last4);
        }

        PaymentActionResult outcome;
        switch (result.Outcome)
        {
            case GatewayAuthorizationOutcome.Authorized when result.Authorization is not null:
                var auth = result.Authorization;
                if (auth.Amount is not null && (auth.Amount.Value != p.Amount || !string.Equals(auth.Currency, p.Currency, StringComparison.OrdinalIgnoreCase)))
                {
                    // Never keep a hold that does not match the order total.
                    await TryVoidMismatchedAsync(orderId, auth.Id);
                    p.MarkAuthorizationOutcome(PaymentStatus.Failed,
                        $"PayPal held {auth.Amount} {auth.Currency} instead of {p.Amount} {p.Currency}; the hold was released.", null, now);
                    outcome = new PaymentActionResult(order, PaymentActionOutcome.Declined, p.FailureReason);
                    break;
                }
                p.RecordAuthorization(auth.Id, auth.Status, PaymentStatus.Authorized, auth.CreatedAt, auth.ExpiresAt, now);
                order.MarkPaymentAuthorized();
                outcome = new PaymentActionResult(order, PaymentActionOutcome.Succeeded);
                break;
            case GatewayAuthorizationOutcome.PendingReview when result.Authorization is not null:
                p.RecordAuthorization(result.Authorization.Id, result.Authorization.Status, PaymentStatus.AuthorizationPending,
                    result.Authorization.CreatedAt, result.Authorization.ExpiresAt, now);
                order.MarkPaymentAuthorized();
                outcome = new PaymentActionResult(order, PaymentActionOutcome.Pending,
                    "PayPal placed the authorization under review; the order can be fulfilled once PayPal clears it.");
                break;
            case GatewayAuthorizationOutcome.PayerActionRequired:
                p.MarkAuthorizationOutcome(PaymentStatus.PayerActionRequired,
                    "PayPal requires the shopper to approve this card payment in a browser (e.g. 3-D Secure). That is not supported by this API; use another card.",
                    null, now);
                outcome = new PaymentActionResult(order, PaymentActionOutcome.PayerActionRequired, p.FailureReason);
                break;
            default:
                p.MarkAuthorizationOutcome(PaymentStatus.Declined, result.Detail ?? "PayPal declined the payment.", null, now);
                outcome = new PaymentActionResult(order, PaymentActionOutcome.Declined, p.FailureReason);
                break;
        }

        await _orders.SaveChangesAsync(CancellationToken.None);
        await _claims.CompleteAsync(claimKey, p.AuthorizationId, CancellationToken.None);
        _logger.LogInformation("Payment for order {OrderId}: {Outcome}, PayPal order {PayPalOrderId}, authorization {AuthorizationId}",
            orderId, outcome.Outcome, p.PayPalOrderId ?? "-", p.AuthorizationId ?? "-");
        return outcome;
    }

    private async Task TryVoidMismatchedAsync(int orderId, string authorizationId)
    {
        try
        {
            await _gateway.VoidAsync(authorizationId, $"eshop-void-{authorizationId}", CancellationToken.None);
        }
        catch (PaymentGatewayException ex)
        {
            _logger.LogWarning("Could not release mismatched authorization {AuthorizationId} of order {OrderId}: {Reason}", authorizationId, orderId, ex.Message);
        }
    }

    // ---------------------------------------------------------------- fulfil (capture)

    public async Task<PaymentActionResult> FulfilAsync(int orderId, CancellationToken ct)
    {
        var order = await LoadOrderAsync(orderId, null, ct);
        if (order.Status == OrderStatus.Fulfilled)
            return new PaymentActionResult(order, PaymentActionOutcome.AlreadyDone, "This order is already fulfilled; nothing was captured again.");
        var payment = order.Payment;
        if (order.Status != OrderStatus.PaymentAuthorized || payment?.AuthorizationId is null)
            throw new PaymentConflictException(
                $"Order {orderId} has no authorized payment to capture (order {order.Status}, payment {payment?.Status.ToString() ?? "none"}).");

        var claimKey = $"capture:{orderId}";
        var claim = await _claims.TryAcquireAsync(claimKey, ct);
        if (claim.Acquisition == ClaimAcquisition.Busy)
            throw new PaymentConflictException($"Order {orderId} is already being fulfilled.");
        if (claim.Acquisition == ClaimAcquisition.Completed)
            return new PaymentActionResult(order, PaymentActionOutcome.AlreadyDone, "This order was already fulfilled.");

        try
        {
            if (payment.Status == PaymentStatus.AuthorizationPending)
            {
                var refreshed = await _gateway.GetAuthorizationAsync(payment.AuthorizationId, ct);
                if (refreshed.IsPending)
                {
                    await _claims.ReleaseAsync(claimKey, CancellationToken.None);
                    return new PaymentActionResult(order, PaymentActionOutcome.Pending,
                        "PayPal is still reviewing this payment; try fulfilling again later.");
                }
                if (!refreshed.IsCapturable)
                {
                    payment.MarkAuthorizationOutcome(PaymentStatus.Declined,
                        $"PayPal did not approve the held payment (authorization status {refreshed.Status}). Ask the shopper to pay again.", null, _time.GetUtcNow());
                    order.ReturnToAwaitingPayment();
                    await _orders.SaveChangesAsync(CancellationToken.None);
                    await _claims.ReleaseAsync(claimKey, CancellationToken.None);
                    return new PaymentActionResult(order, PaymentActionOutcome.Declined, payment.FailureReason);
                }
                payment.RecordAuthorization(refreshed.Id, refreshed.Status, PaymentStatus.Authorized,
                    refreshed.CreatedAt ?? payment.AuthorizedAt, refreshed.ExpiresAt ?? payment.AuthorizationExpiresAt, _time.GetUtcNow());
                await _orders.SaveChangesAsync(CancellationToken.None);
            }

            var capture = await CaptureWithRenewalAsync(order, payment);
            var now = _time.GetUtcNow();
            if (capture.IsFailed)
            {
                payment.RecordFailure($"PayPal reported the capture as {capture.Status}; no money was taken. The hold may still be in place.", null, now);
                await _orders.SaveChangesAsync(CancellationToken.None);
                await _claims.ReleaseAsync(claimKey, CancellationToken.None);
                return new PaymentActionResult(order, PaymentActionOutcome.Declined, payment.FailureReason);
            }

            payment.RecordCapture(capture.Id, capture.Status, capture.IsPending, capture.Amount, capture.PayPalFee, capture.NetAmount, capture.CreatedAt, now);
            order.MarkFulfilled(now);
            await _orders.SaveChangesAsync(CancellationToken.None);
            await _claims.CompleteAsync(claimKey, capture.Id, CancellationToken.None);
            _logger.LogInformation("Order {OrderId} fulfilled; capture {CaptureId} {Status} {Amount} fee {Fee} net {Net}",
                orderId, capture.Id, capture.Status, capture.Amount, capture.PayPalFee?.ToString() ?? "-", capture.NetAmount?.ToString() ?? "-");
            return new PaymentActionResult(order, capture.IsPending ? PaymentActionOutcome.Pending : PaymentActionOutcome.Succeeded,
                capture.IsPending ? "PayPal accepted the capture; settlement is pending." : null);
        }
        catch (PaymentOutcomeUnknownException)
        {
            payment.MarkUnsettled(UnsettledPaymentOperation.Capture,
                "PayPal did not confirm the capture. Repeat the fulfil request to settle it; the shopper will not be charged twice.", _time.GetUtcNow());
            await _orders.SaveChangesAsync(CancellationToken.None);
            await _claims.MarkUnknownAsync(claimKey, CancellationToken.None);
            return new PaymentActionResult(order, PaymentActionOutcome.OutcomeUnknown, payment.FailureReason);
        }
        catch (AuthorizationNotRenewableException ex)
        {
            payment.MarkAuthorizationOutcome(PaymentStatus.AuthorizationExpired, ex.Message, ex.DebugId, _time.GetUtcNow());
            order.ReturnToAwaitingPayment();
            await _orders.SaveChangesAsync(CancellationToken.None);
            await _claims.ReleaseAsync(claimKey, CancellationToken.None);
            throw;
        }
        catch (PaymentGatewayException ex)
        {
            payment.RecordFailure($"Capture failed: {ex.Message}", ex.DebugId, _time.GetUtcNow());
            await _orders.SaveChangesAsync(CancellationToken.None);
            await _claims.ReleaseAsync(claimKey, CancellationToken.None);
            throw;
        }
    }

    /// <summary>
    /// Captures the order's authorization. A stale authorization (past PayPal's honour period) is renewed
    /// first; a capture PayPal refuses because the hold went stale is renewed and retried once. When the hold
    /// can no longer be renewed, throws <see cref="AuthorizationNotRenewableException"/> with operator guidance.
    /// </summary>
    private async Task<GatewayCapture> CaptureWithRenewalAsync(Order order, Payment payment)
    {
        var orderId = order.Id;
        var now = _time.GetUtcNow();
        if (payment.AuthorizationExpiresAt is { } expiresAt && expiresAt <= now)
            throw NotRenewable(order, payment, $"the hold expired on {expiresAt:u}", null, null);

        var renewed = false;
        PaymentGatewayException? renewalError = null;
        if (payment.AuthorizedAt is { } authorizedAt && now - authorizedAt >= AuthorizationHonorPeriod)
        {
            renewalError = await TryRenewAsync(order, payment);
            renewed = renewalError is null;
        }

        try
        {
            return await _gateway.CaptureAsync(payment.AuthorizationId!, payment.Amount, payment.Currency,
                $"eshop-capture-{payment.AuthorizationId}", CancellationToken.None);
        }
        catch (PaymentGatewayException captureError) when (captureError.Kind == PaymentGatewayErrorKind.Rejected)
        {
            // Was the refusal because the hold went stale? Ask PayPal for the authorization's state.
            GatewayAuthorization? state = null;
            try { state = await _gateway.GetAuthorizationAsync(payment.AuthorizationId!, CancellationToken.None); }
            catch (PaymentGatewayException readError)
            {
                _logger.LogWarning("Could not read authorization {AuthorizationId} after a refused capture: {Reason}", payment.AuthorizationId!, readError.Message);
            }

            var expired = state?.ExpiresAt is { } exp && exp <= _time.GetUtcNow();
            if (state is not null && (state.IsVoided || state.IsDenied || expired || !(state.IsCapturable || state.IsPending)))
            {
                throw NotRenewable(order, payment, $"PayPal reports the hold as {state.Status}{(expired ? " and expired" : string.Empty)}",
                    captureError, renewalError);
            }

            if (!renewed && renewalError is null && state is not null && state.IsCapturable)
            {
                renewalError = await TryRenewAsync(order, payment);
                if (renewalError is null)
                {
                    return await _gateway.CaptureAsync(payment.AuthorizationId!, payment.Amount, payment.Currency,
                        $"eshop-capture-{payment.AuthorizationId}", CancellationToken.None);
                }
                throw NotRenewable(order, payment, "PayPal refused to capture the hold and refused to renew it", captureError, renewalError);
            }

            if (renewalError is not null)
                throw NotRenewable(order, payment, "the hold is past PayPal's honour period, PayPal refused to renew it and refused the capture", captureError, renewalError);

            throw new PaymentGatewayException(captureError.Kind,
                $"PayPal refused to capture the payment for order {orderId}: {captureError.Message}",
                captureError.ProviderStatusCode, captureError.ProviderErrorName, captureError.DebugId, captureError.Issues, captureError);
        }
    }

    /// <summary>Reauthorizes the current hold; returns PayPal's refusal, or null on success.</summary>
    private async Task<PaymentGatewayException?> TryRenewAsync(Order order, Payment payment)
    {
        var oldId = payment.AuthorizationId!;
        try
        {
            var renewed = await _gateway.ReauthorizeAsync(oldId, payment.Amount, payment.Currency,
                $"eshop-reauth-{oldId}", CancellationToken.None);
            payment.RecordReauthorization(renewed.Id, renewed.Status, renewed.CreatedAt, renewed.ExpiresAt, _time.GetUtcNow());
            await _orders.SaveChangesAsync(CancellationToken.None);
            _logger.LogInformation("Renewed stale authorization {Old} of order {OrderId} as {New}", oldId, order.Id, renewed.Id);
            return null;
        }
        catch (PaymentGatewayException ex) when (ex.Kind is PaymentGatewayErrorKind.Rejected or PaymentGatewayErrorKind.NotFound)
        {
            _logger.LogWarning("PayPal refused to renew authorization {AuthorizationId} of order {OrderId} (debug id {DebugId}): {Reason}",
                oldId, order.Id, ex.DebugId ?? "n/a", ex.Message);
            return ex;
        }
    }

    private static AuthorizationNotRenewableException NotRenewable(Order order, Payment payment, string why,
        PaymentGatewayException? captureError, PaymentGatewayException? renewalError)
    {
        var details = new List<string>();
        if (renewalError is not null) details.Add($"renewal refused: {renewalError.Message}");
        if (captureError is not null) details.Add($"capture refused: {captureError.Message}");
        var debugId = captureError?.DebugId ?? renewalError?.DebugId;
        var message =
            $"Order {order.Id} cannot be fulfilled: {why}, so the funds held by authorization {payment.AuthorizationId} can no longer be captured or renewed. " +
            "No money was taken. Ask the shopper to pay again (POST /api/orders/" + order.Id + "/pay) and then fulfil, or cancel the order." +
            (details.Count > 0 ? " PayPal: " + string.Join("; ", details) + "." : string.Empty) +
            (debugId is not null ? $" PayPal debug id: {debugId}." : string.Empty);
        return new AuthorizationNotRenewableException(message, debugId);
    }

    // ---------------------------------------------------------------- cancel (void)

    public async Task<PaymentActionResult> CancelAsync(int orderId, CancellationToken ct)
    {
        var order = await LoadOrderAsync(orderId, null, ct);
        if (order.Status == OrderStatus.Cancelled)
            return new PaymentActionResult(order, PaymentActionOutcome.AlreadyDone, "This order is already cancelled.");
        if (order.Status == OrderStatus.Fulfilled)
            throw new PaymentConflictException($"Order {orderId} is already fulfilled and its payment captured; refund it instead of cancelling.");

        var payment = order.Payment;
        if (payment is not null && payment.Status == PaymentStatus.Authorizing)
            throw new PaymentConflictException(
                $"A payment attempt for order {orderId} has not settled yet; repeat the pay request to settle it before cancelling.");

        var holdsFunds = payment is not null && payment.AuthorizationId is not null
            && payment.Status is PaymentStatus.Authorized or PaymentStatus.AuthorizationPending;
        if (!holdsFunds)
        {
            order.MarkCancelled(_time.GetUtcNow());
            await _orders.SaveChangesAsync(CancellationToken.None);
            return new PaymentActionResult(order, PaymentActionOutcome.Succeeded, "No funds were held for this order.");
        }

        var p = payment!;
        var claimKey = $"void:{orderId}";
        var claim = await _claims.TryAcquireAsync(claimKey, ct);
        if (claim.Acquisition == ClaimAcquisition.Busy)
            throw new PaymentConflictException($"Order {orderId} is already being cancelled.");
        if (claim.Acquisition == ClaimAcquisition.Completed)
            return new PaymentActionResult(order, PaymentActionOutcome.AlreadyDone, "This order was already cancelled.");

        try
        {
            GatewayAuthorization voided;
            try
            {
                voided = await _gateway.VoidAsync(p.AuthorizationId!, $"eshop-void-{p.AuthorizationId}", CancellationToken.None);
            }
            catch (PaymentGatewayException ex) when (ex.Kind is PaymentGatewayErrorKind.Rejected or PaymentGatewayErrorKind.NotFound)
            {
                // Already released (voided / expired / denied)? Then nothing is held and the cancel can complete.
                var state = await _gateway.GetAuthorizationAsync(p.AuthorizationId!, CancellationToken.None);
                var lapsed = state.ExpiresAt is { } exp && exp <= _time.GetUtcNow();
                if (!(state.IsVoided || state.IsDenied || lapsed))
                {
                    throw new PaymentGatewayException(ex.Kind, $"PayPal refused to release the hold for order {orderId}: {ex.Message}",
                        ex.ProviderStatusCode, ex.ProviderErrorName, ex.DebugId, ex.Issues, ex);
                }
                voided = state;
            }

            var now = _time.GetUtcNow();
            p.RecordVoid(voided.Status, now);
            order.MarkCancelled(now);
            await _orders.SaveChangesAsync(CancellationToken.None);
            await _claims.CompleteAsync(claimKey, p.AuthorizationId, CancellationToken.None);
            _logger.LogInformation("Order {OrderId} cancelled; authorization {AuthorizationId} {Status}", orderId, p.AuthorizationId!, voided.Status);
            return new PaymentActionResult(order, PaymentActionOutcome.Succeeded);
        }
        catch (PaymentOutcomeUnknownException)
        {
            p.MarkUnsettled(UnsettledPaymentOperation.Void,
                "PayPal did not confirm that the hold was released. Repeat the cancel request to settle it.", _time.GetUtcNow());
            await _orders.SaveChangesAsync(CancellationToken.None);
            await _claims.MarkUnknownAsync(claimKey, CancellationToken.None);
            return new PaymentActionResult(order, PaymentActionOutcome.OutcomeUnknown, p.FailureReason);
        }
        catch (PaymentGatewayException ex)
        {
            p.RecordFailure($"Cancel failed: {ex.Message}", ex.DebugId, _time.GetUtcNow());
            await _orders.SaveChangesAsync(CancellationToken.None);
            await _claims.ReleaseAsync(claimKey, CancellationToken.None);
            throw;
        }
    }

    // ---------------------------------------------------------------- refunds

    public async Task<PaymentActionResult> RefundAsync(string buyerId, int orderId, decimal? amount, string? idempotencyKey, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey) || !IdempotencyKeyPattern.IsMatch(idempotencyKey))
            throw new PaymentValidationException("An idempotency key (1-64 characters: letters, digits, '_', '-', '.', ':') is required for refunds.");
        if (amount is not null && (amount <= 0m || !MoneyFormat.IsRepresentable(amount.Value, Currency)))
            throw new PaymentValidationException($"The refund amount must be a positive {Currency} amount.");

        // Ownership / state check without tracking, so the tracked load below (after the lock) reads fresh state.
        var snapshot = await _orders.FirstOrDefaultAsync(new OrderWithPaymentSpec(orderId, buyerId, asNoTracking: true), ct)
            ?? throw new PaymentNotFoundException($"Order {orderId} was not found.");
        if (snapshot.Payment?.CaptureId is null)
            throw new PaymentConflictException($"Order {orderId} has no captured payment to refund (fulfil it first).");

        var claimKey = $"refund:{orderId}:{idempotencyKey}";
        var claim = await _claims.TryAcquireAsync(claimKey, ct);
        if (claim.Acquisition == ClaimAcquisition.Busy)
            throw new PaymentConflictException($"A refund with idempotency key '{idempotencyKey}' is already being processed.");

        if (claim.Acquisition is ClaimAcquisition.Completed or ClaimAcquisition.TakenOver)
        {
            var order = await LoadOrderAsync(orderId, buyerId, ct);
            var existing = order.Payment!.Refunds.Where(r => r.IdempotencyKey == idempotencyKey && r.Status != RefundStatus.Failed)
                .OrderByDescending(r => r.Id).FirstOrDefault();
            if (existing is not null && amount is not null && existing.Amount != amount)
            {
                if (claim.Acquisition == ClaimAcquisition.TakenOver) await _claims.MarkUnknownAsync(claimKey, CancellationToken.None);
                throw new PaymentConflictException(
                    $"Idempotency key '{idempotencyKey}' was already used for a refund of {existing.Amount} {existing.Currency}; use a new key for a different refund.");
            }
            if (claim.Acquisition == ClaimAcquisition.Completed)
            {
                if (existing is null)
                    throw new PaymentConflictException($"Idempotency key '{idempotencyKey}' was already used on order {orderId}.");
                return new PaymentActionResult(order, PaymentActionOutcome.AlreadyDone, "This refund was already processed; nothing was refunded again.", existing);
            }
            if (existing is not null && existing.PayPalRequestId is not null)
            {
                // A previous attempt's outcome is unknown (or it was abandoned): replay it with the same PayPal-Request-Id.
                return await SendRefundAsync(order, existing, claimKey);
            }
        }

        // New refund: serialise the "refundable balance" check per order, then reserve the amount.
        var lockKey = $"refund-lock:{orderId}";
        // The lock only covers the balance check and the reservation (milliseconds), so wait for it briefly.
        var orderLock = await _claims.TryAcquireAsync(lockKey, ct);
        for (var wait = 0; orderLock.Acquisition is ClaimAcquisition.Busy && wait < 20; wait++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(150), ct);
            orderLock = await _claims.TryAcquireAsync(lockKey, ct);
        }
        if (orderLock.Acquisition is ClaimAcquisition.Busy)
        {
            await _claims.ReleaseAsync(claimKey, CancellationToken.None);
            throw new PaymentConflictException($"Another refund for order {orderId} is being recorded; retry in a moment.");
        }

        PaymentRefund refund;
        Order tracked;
        try
        {
            tracked = await LoadOrderAsync(orderId, buyerId, ct);
            var payment = tracked.Payment!;
            if (payment.Status is not (PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded))
                throw new PaymentConflictException($"Order {orderId}'s payment is {payment.Status}; only a completed capture can be refunded.");

            var requested = amount ?? payment.RefundableAmount;
            if (requested <= 0m)
                throw new PaymentConflictException($"Order {orderId} has nothing left to refund (captured {payment.CapturedAmount} {payment.Currency}, all of it refunded or being refunded).");
            if (requested > payment.RefundableAmount)
                throw new PaymentConflictException(
                    $"A refund of {requested} {payment.Currency} exceeds what is left to refund on order {orderId} ({payment.RefundableAmount} {payment.Currency} of {payment.CapturedAmount} {payment.Currency} captured).");

            var priorFailures = payment.Refunds.Count(r => r.IdempotencyKey == idempotencyKey);
            refund = payment.AddRefund(idempotencyKey, requested, _time.GetUtcNow());
            // PayPal capture ids are globally unique, so this key can never collide with another order or installation.
            refund.AssignRequestId($"eshop-refund-{payment.CaptureId}-{idempotencyKey}-{priorFailures + 1}");
            await _orders.SaveChangesAsync(CancellationToken.None);
        }
        catch
        {
            await _claims.ReleaseAsync(claimKey, CancellationToken.None);
            throw;
        }
        finally
        {
            await _claims.ReleaseAsync(lockKey, CancellationToken.None);
        }

        return await SendRefundAsync(tracked, refund, claimKey);
    }

    private async Task<PaymentActionResult> SendRefundAsync(Order order, PaymentRefund refund, string claimKey)
    {
        var payment = order.Payment!;
        try
        {
            var result = await _gateway.RefundAsync(payment.CaptureId!, refund.Amount, refund.Currency, refund.PayPalRequestId!,
                $"eshop-refund-{order.Id}-{refund.Id}", CancellationToken.None);
            var now = _time.GetUtcNow();
            if (result.IsFailed)
            {
                refund.RecordResult(result.Id, result.Status, RefundStatus.Failed, now);
                refund.MarkFailed($"PayPal reported the refund as {result.Status}.", null, now);
                payment.RefreshRefundStatus(now);
                await _orders.SaveChangesAsync(CancellationToken.None);
                await _claims.ReleaseAsync(claimKey, CancellationToken.None);
                return new PaymentActionResult(order, PaymentActionOutcome.Declined, $"PayPal reported the refund as {result.Status}.", refund);
            }

            refund.RecordResult(result.Id, result.Status, result.IsCompleted ? RefundStatus.Completed : RefundStatus.Pending, now);
            payment.RefreshRefundStatus(now);
            await _orders.SaveChangesAsync(CancellationToken.None);
            await _claims.CompleteAsync(claimKey, refund.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), CancellationToken.None);
            _logger.LogInformation("Refund {RefundId} of order {OrderId}: PayPal refund {PayPalRefundId} {Status} {Amount}",
                refund.Id, order.Id, result.Id, result.Status, refund.Amount);
            return new PaymentActionResult(order, result.IsCompleted ? PaymentActionOutcome.Succeeded : PaymentActionOutcome.Pending,
                result.IsCompleted ? null : "PayPal accepted the refund; it is pending.", refund);
        }
        catch (PaymentOutcomeUnknownException)
        {
            refund.MarkUnknown("PayPal did not confirm the refund. Repeat the request with the same idempotency key to settle it; it will not refund twice.", _time.GetUtcNow());
            await _orders.SaveChangesAsync(CancellationToken.None);
            await _claims.MarkUnknownAsync(claimKey, CancellationToken.None);
            return new PaymentActionResult(order, PaymentActionOutcome.OutcomeUnknown, refund.FailureReason, refund);
        }
        catch (PaymentGatewayException ex)
        {
            var now = _time.GetUtcNow();
            refund.MarkFailed(ex.Message, ex.DebugId, now);
            payment.RefreshRefundStatus(now);
            await _orders.SaveChangesAsync(CancellationToken.None);
            await _claims.ReleaseAsync(claimKey, CancellationToken.None);
            if (ex.Kind is PaymentGatewayErrorKind.Rejected or PaymentGatewayErrorKind.NotFound)
            {
                return new PaymentActionResult(order, PaymentActionOutcome.Declined,
                    $"PayPal refused the refund: {ex.Message}" + (ex.DebugId is null ? string.Empty : $" (PayPal debug id {ex.DebugId})"), refund);
            }
            throw;
        }
    }

    // ---------------------------------------------------------------- helpers

    private async Task<Order> LoadOrderAsync(int orderId, string? buyerId, CancellationToken ct) =>
        await _orders.FirstOrDefaultAsync(new OrderWithPaymentSpec(orderId, buyerId), ct)
        ?? throw new PaymentNotFoundException($"Order {orderId} was not found.");
}

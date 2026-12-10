using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.ApplicationCore.Specifications;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

public sealed record OrderLine(int CatalogItemId, int Quantity);

public sealed record OrderWithPayment(Order Order, OrderPayment? Payment);

public sealed record RefundOutcome(Order Order, OrderPayment Payment, PaymentRefund Refund, bool Created);

/// <summary>
/// Places orders and moves their money: hold at checkout, capture at fulfilment, release on cancel, return on refund.
/// Every provider write follows claim → provider call → record result; the claim (a primary-key insert) stops a
/// double-click or two operators from reaching the provider twice, and provider idempotency keys make replays harmless.
/// </summary>
public class OrderPaymentService
{
    private static readonly TimeSpan OperationLease = TimeSpan.FromMinutes(5);

    /// <summary>A hold is honoured for three days; after that it must be renewed before capture.</summary>
    public static readonly TimeSpan HonorPeriod = TimeSpan.FromDays(3);

    /// <summary>A hold can be renewed only within 29 days of the original authorization.</summary>
    public static readonly TimeSpan RenewalWindow = TimeSpan.FromDays(29);

    private static readonly Regex RefundKeyPattern = new("^[A-Za-z0-9_-]{1,64}$", RegexOptions.Compiled);

    private readonly IRepository<Order> _orders;
    private readonly IRepository<OrderPayment> _payments;
    private readonly IRepository<Buyer> _buyers;
    private readonly IRepository<CatalogItem> _catalogItems;
    private readonly IUriComposer _uriComposer;
    private readonly IPaymentGateway _gateway;
    private readonly IPaymentClaimStore _claims;
    private readonly IAppLogger<OrderPaymentService> _logger;
    private readonly Func<DateTimeOffset> _clock;

    public OrderPaymentService(IRepository<Order> orders, IRepository<OrderPayment> payments, IRepository<Buyer> buyers,
        IRepository<CatalogItem> catalogItems, IUriComposer uriComposer, IPaymentGateway gateway, IPaymentClaimStore claims,
        IAppLogger<OrderPaymentService> logger)
        : this(orders, payments, buyers, catalogItems, uriComposer, gateway, claims, logger, () => DateTimeOffset.UtcNow)
    {
    }

    public OrderPaymentService(IRepository<Order> orders, IRepository<OrderPayment> payments, IRepository<Buyer> buyers,
        IRepository<CatalogItem> catalogItems, IUriComposer uriComposer, IPaymentGateway gateway, IPaymentClaimStore claims,
        IAppLogger<OrderPaymentService> logger, Func<DateTimeOffset> clock)
    {
        _orders = orders;
        _payments = payments;
        _buyers = buyers;
        _catalogItems = catalogItems;
        _uriComposer = uriComposer;
        _gateway = gateway;
        _claims = claims;
        _logger = logger;
        _clock = clock;
    }

    // ---------------------------------------------------------------- orders

    public async Task<Order> PlaceOrderAsync(string buyerId, IReadOnlyList<OrderLine> lines, Address shipTo, CancellationToken ct)
    {
        if (lines is null || lines.Count == 0)
        {
            throw new PaymentValidationException("An order needs at least one item.");
        }
        if (lines.Any(l => l.Quantity < 1 || l.Quantity > 1000))
        {
            throw new PaymentValidationException("Each item quantity must be between 1 and 1000.");
        }
        if (shipTo is null || string.IsNullOrWhiteSpace(shipTo.Street) || string.IsNullOrWhiteSpace(shipTo.City)
            || string.IsNullOrWhiteSpace(shipTo.Country) || string.IsNullOrWhiteSpace(shipTo.ZipCode))
        {
            throw new PaymentValidationException("A shipping address with street, city, country and zip code is required.");
        }

        var merged = lines.GroupBy(l => l.CatalogItemId)
            .Select(g => new OrderLine(g.Key, g.Sum(l => l.Quantity)))
            .ToList();
        var ids = merged.Select(l => l.CatalogItemId).ToArray();
        var catalogItems = await _catalogItems.ListAsync(new CatalogItemsSpecification(ids), ct);
        var missing = ids.Except(catalogItems.Select(c => c.Id)).ToList();
        if (missing.Count > 0)
        {
            throw new PaymentValidationException($"Unknown catalog item id(s): {string.Join(", ", missing)}.");
        }

        var orderItems = merged.Select(line =>
        {
            var item = catalogItems.First(c => c.Id == line.CatalogItemId);
            var ordered = new CatalogItemOrdered(item.Id, item.Name, _uriComposer.ComposePicUri(item.PictureUri));
            return new OrderItem(ordered, item.Price, line.Quantity);
        }).ToList();

        var order = new Order(buyerId, shipTo, orderItems);
        CurrencyRules.EnsureValidAmount(order.Total(), _gateway.Currency, "Order total");
        await _orders.AddAsync(order, ct);
        _logger.LogInformation("Order {OrderId} placed by buyer {BuyerId} for {Total} {Currency}", order.Id, buyerId, order.Total(), _gateway.Currency);
        return order;
    }

    public async Task<IReadOnlyList<OrderWithPayment>> ListBuyerOrdersAsync(string buyerId, CancellationToken ct)
    {
        var orders = await _orders.ListAsync(new CustomerOrdersWithItemsSpecification(buyerId), ct);
        var payments = await _payments.ListAsync(new OrderPaymentsByOrderIdsSpec(orders.Select(o => o.Id).ToArray()), ct);
        return orders
            .OrderByDescending(o => o.OrderDate)
            .Select(o => new OrderWithPayment(o, payments.FirstOrDefault(p => p.OrderId == o.Id && p.BuyerId == buyerId)))
            .ToList();
    }

    // ---------------------------------------------------------------- pay (authorize)

    /// <summary>Puts a hold on the order total — with one-off card details or with one of the buyer's saved cards.</summary>
    public async Task<OrderWithPayment> PayAsync(string buyerId, int orderId, CardDetails? card, int? paymentMethodId, CancellationToken ct)
    {
        if ((card is null) == (paymentMethodId is null))
        {
            throw new PaymentValidationException("Provide either card details or a saved paymentMethodId (exactly one of them).");
        }

        await using var claim = await _claims.AcquireAsync($"pay:{orderId}", OperationLease,
            "A payment for this order is already being processed. Retry shortly to see its result.", ct);

        var order = await LoadOwnedOrderAsync(buyerId, orderId, ct);
        var payment = await _payments.FirstOrDefaultAsync(new OrderPaymentByOrderIdSpec(orderId), ct);

        switch (order.Status)
        {
            case OrderStatus.Cancelled:
                throw new PaymentConflictException($"Order {orderId} was cancelled and cannot be paid.");
            case OrderStatus.PaymentAuthorized:
            case OrderStatus.Fulfilled:
                return new OrderWithPayment(order, payment); // already paid: a repeat request changes nothing
        }

        // Resolve the instrument: a saved card must be the caller's own and still active.
        string? vaultTokenId = null;
        var lastDigits = card?.LastDigits;
        if (paymentMethodId is not null)
        {
            var buyer = await _buyers.FirstOrDefaultAsync(new BuyerWithPaymentMethodsSpec(buyerId), ct);
            var method = buyer?.FindActivePaymentMethod(paymentMethodId.Value);
            if (method?.CardId is null)
            {
                throw new ResourceNotFoundException($"Payment method {paymentMethodId} was not found.");
            }
            vaultTokenId = method.CardId;
            lastDigits = method.Last4;
        }
        else
        {
            PaymentInputValidator.Validate(card!);
        }

        var amount = order.Total();
        var currency = _gateway.Currency;
        CurrencyRules.EnsureValidAmount(amount, currency, "Order total");

        AuthorizationResult result;
        if (payment is not null && payment.Status == PaymentStatus.AuthorizationPending && payment.AuthorizationId is not null)
        {
            // The provider accepted the hold earlier but had not confirmed it; re-read instead of authorizing again.
            var snapshot = await _gateway.GetAuthorizationAsync(payment.AuthorizationId, ct);
            result = new AuthorizationResult(MapSnapshot(snapshot), payment.ProviderOrderId, snapshot.AuthorizationId, snapshot.Status,
                snapshot.Amount, payment.Currency, snapshot.CreatedAt, snapshot.ExpiresAt, null, null, null);
            return await ApplyAuthorizationAsync(order, payment, result, ct);
        }

        if (payment is not null && (payment.Status is PaymentStatus.OutcomeUnknown or PaymentStatus.Authorizing)
            && payment.PendingOperation is null or PaymentOperation.Authorize)
        {
            // A previous attempt may have reached the provider: settle it before (possibly) placing a hold.
            result = payment.ProviderOrderId is not null
                ? await _gateway.FindAuthorizationAsync(payment.ProviderOrderId, ct)
                : await AuthorizeWithGatewayAsync(order, payment, card, vaultTokenId, ct);
            return await ApplyAuthorizationAsync(order, payment, result, ct);
        }

        if (payment is null)
        {
            payment = new OrderPayment(orderId, buyerId, amount, currency);
            payment.BeginAuthorization(amount, currency, paymentMethodId, lastDigits);
            await _payments.AddAsync(payment, ct);
        }
        else if (payment.CanStartNewAttempt)
        {
            payment.BeginAuthorization(amount, currency, paymentMethodId, lastDigits);
            await _payments.SaveChangesAsync(ct);
        }
        else
        {
            throw new PaymentConflictException($"Order {orderId} payment is {payment.Status}; it cannot be paid again.");
        }

        result = await AuthorizeWithGatewayAsync(order, payment, card, vaultTokenId, ct);
        return await ApplyAuthorizationAsync(order, payment, result, ct);
    }

    private async Task<AuthorizationResult> AuthorizeWithGatewayAsync(Order order, OrderPayment payment, CardDetails? card,
        string? vaultTokenId, CancellationToken ct)
    {
        var command = new AuthorizePaymentCommand(
            payment.AuthorizeRequestId,
            payment.Amount,
            payment.Currency,
            payment.InvoiceId,
            $"eshop-order-{order.Id}",
            $"eShopOnWeb order {order.Id}",
            card,
            vaultTokenId);

        try
        {
            return await _gateway.AuthorizeAsync(command, ct);
        }
        catch (PaymentProviderException ex) when (ex.Failure == PaymentProviderFailure.Rejected)
        {
            payment.MarkDeclined(ex.Message);
            await _payments.SaveChangesAsync(CancellationToken.None);
            _logger.LogWarning("Authorization for order {OrderId} refused by the provider: {Error} (debug id {DebugId})", order.Id, ex.ProviderErrorName ?? "", ex.DebugId ?? "");
            throw new PaymentDeclinedException($"The payment was declined: {ex.Message}");
        }
        catch (PaymentProviderException ex)
        {
            // The provider may have acted (5xx / transport): keep the same idempotency key so the next attempt settles it.
            payment.MarkOutcomeUnknown(PaymentOperation.Authorize, ex.Message);
            await _payments.SaveChangesAsync(CancellationToken.None);
            throw;
        }
    }

    private async Task<OrderWithPayment> ApplyAuthorizationAsync(Order order, OrderPayment payment, AuthorizationResult result, CancellationToken ct)
    {
        payment.RecordProviderOrder(result.ProviderOrderId, result.CardBrand, result.CardLastDigits);
        Exception? toThrow = null;

        switch (result.Outcome)
        {
            case AuthorizationOutcome.Authorized:
            case AuthorizationOutcome.Pending:
                if (result.AuthorizationId is null)
                {
                    payment.MarkOutcomeUnknown(PaymentOperation.Authorize, "The provider did not return an authorization id.");
                    break;
                }
                if (result.Amount is not null && (result.Amount != payment.Amount
                    || !string.Equals(result.Currency ?? payment.Currency, payment.Currency, StringComparison.OrdinalIgnoreCase)))
                {
                    // Never keep a hold that is not the order total to the cent.
                    await ReleaseMismatchedHoldAsync(payment, result.AuthorizationId, ct);
                    payment.MarkDeclined($"The provider held {result.Amount} {result.Currency} instead of {payment.Amount} {payment.Currency}; the hold was released.");
                    toThrow = new PaymentDeclinedException(payment.LastError!);
                    break;
                }
                payment.RecordAuthorization(result.AuthorizationId, result.AuthorizationStatus,
                    held: result.Outcome == AuthorizationOutcome.Authorized,
                    pending: result.Outcome == AuthorizationOutcome.Pending,
                    result.CreatedAt, result.ExpiresAt);
                if (result.Outcome == AuthorizationOutcome.Authorized)
                {
                    order.MarkPaymentAuthorized();
                }
                break;

            case AuthorizationOutcome.Declined:
                payment.MarkDeclined(result.Detail ?? "The card was declined.");
                if (result.AuthorizationId is not null) payment.RecordAuthorizationStatus(result.AuthorizationStatus);
                toThrow = new PaymentDeclinedException($"The payment was declined: {payment.LastError}");
                break;

            case AuthorizationOutcome.PayerActionRequired:
                payment.MarkActionRequired(
                    "PayPal requires the shopper to approve this card payment in a browser (e.g. 3-D Secure). " +
                    "This integration does not support browser approval; nothing is held.");
                toThrow = new PaymentActionRequiredException(payment.LastError!);
                break;

            default:
                payment.MarkOutcomeUnknown(PaymentOperation.Authorize,
                    result.Detail ?? "The provider's answer could not be read; repeat the request to settle it.");
                break;
        }

        await _payments.SaveChangesAsync(CancellationToken.None);
        _logger.LogInformation("Order {OrderId} payment {Status}: provider order {ProviderOrderId}, authorization {AuthorizationId} ({AuthorizationStatus})",
            order.Id, payment.Status, payment.ProviderOrderId ?? "-", payment.AuthorizationId ?? "-", payment.AuthorizationStatus ?? "-");

        if (toThrow is not null) throw toThrow;
        return new OrderWithPayment(order, payment);
    }

    private async Task ReleaseMismatchedHoldAsync(OrderPayment payment, string authorizationId, CancellationToken ct)
    {
        try
        {
            await _gateway.VoidAsync(authorizationId, $"{payment.Reference}-v-{authorizationId}", ct);
        }
        catch (PaymentProviderException ex)
        {
            _logger.LogWarning("Could not release mismatched hold {AuthorizationId} for order {OrderId}: {Message}", authorizationId, payment.OrderId, ex.Message);
        }
    }

    private static AuthorizationOutcome MapSnapshot(AuthorizationSnapshot snapshot) => snapshot.Status switch
    {
        "CREATED" => AuthorizationOutcome.Authorized,
        "PENDING" => AuthorizationOutcome.Pending,
        "DENIED" or "VOIDED" => AuthorizationOutcome.Declined,
        _ => AuthorizationOutcome.Unknown
    };

    // ---------------------------------------------------------------- fulfil (capture)

    /// <summary>Operator action: takes the held money. A stale hold is renewed first.</summary>
    public async Task<OrderWithPayment> FulfilAsync(int orderId, CancellationToken ct)
    {
        await using var claim = await _claims.AcquireAsync($"settle:{orderId}", OperationLease,
            "A fulfilment or cancellation of this order is already in progress. Retry shortly to see its result.", ct);

        var order = await _orders.FirstOrDefaultAsync(new OrderWithItemsByIdSpec(orderId), ct)
            ?? throw new ResourceNotFoundException($"Order {orderId} was not found.");
        var payment = await _payments.FirstOrDefaultAsync(new OrderPaymentByOrderIdSpec(orderId), ct);

        switch (order.Status)
        {
            case OrderStatus.Fulfilled:
                return new OrderWithPayment(order, payment);
            case OrderStatus.Cancelled:
                throw new PaymentConflictException($"Order {orderId} was cancelled; there is nothing to fulfil.");
            case OrderStatus.AwaitingPayment:
                throw new PaymentConflictException(
                    $"Order {orderId} has no payment hold (payment status: {payment?.Status.ToString() ?? "none"}). " +
                    "The shopper must pay before the order can be fulfilled.");
        }

        if (payment is null || payment.AuthorizationId is null)
        {
            throw new PaymentConflictException($"Order {orderId} is marked paid but has no recorded hold; it cannot be captured.");
        }

        if (payment.IsCaptured)
        {
            order.MarkFulfilled();
            await _orders.SaveChangesAsync(CancellationToken.None);
            return new OrderWithPayment(order, payment);
        }

        if ((payment.Status == PaymentStatus.Capturing || payment is { Status: PaymentStatus.OutcomeUnknown, PendingOperation: PaymentOperation.Capture })
            && payment.ProviderOrderId is not null)
        {
            // An earlier capture may have landed: look before capturing again.
            var existing = await _gateway.FindCaptureAsync(payment.ProviderOrderId, ct);
            if (existing is not null)
            {
                return await RecordCaptureAsync(order, payment, existing);
            }
        }

        if (payment.Status is not (PaymentStatus.Authorized or PaymentStatus.Capturing or PaymentStatus.OutcomeUnknown))
        {
            throw new PaymentConflictException($"Order {orderId} payment is {payment.Status}; it cannot be captured.");
        }

        var renewed = await EnsureFreshHoldAsync(order, payment, ct);
        if (payment.IsCaptured)
        {
            return new OrderWithPayment(order, payment);
        }

        payment.BeginCapture();
        await _payments.SaveChangesAsync(ct);

        CaptureResult capture;
        try
        {
            capture = await CaptureWithGatewayAsync(payment, ct);
        }
        catch (PaymentProviderException ex) when (ex.Failure == PaymentProviderFailure.Rejected && !renewed)
        {
            // The provider refused: the most common cause is a hold that went stale. Re-read it and renew if so.
            var snapshot = await _gateway.GetAuthorizationAsync(payment.AuthorizationId!, ct);
            payment.RecordAuthorizationStatus(snapshot.Status);
            if (!IsStale(payment, snapshot))
            {
                payment.AbortCapture(ex.Message);
                await _payments.SaveChangesAsync(CancellationToken.None);
                throw;
            }
            payment.AbortCapture(ex.Message);
            await RenewHoldAsync(order, payment, snapshot, ex.Message, ct);
            payment.BeginCapture();
            await _payments.SaveChangesAsync(ct);
            capture = await CaptureWithGatewayAsync(payment, ct);
        }

        return await RecordCaptureAsync(order, payment, capture);
    }

    private async Task<CaptureResult> CaptureWithGatewayAsync(OrderPayment payment, CancellationToken ct)
    {
        try
        {
            return await _gateway.CaptureAsync(payment.AuthorizationId!, payment.Amount, payment.Currency, payment.InvoiceId,
                $"{payment.Reference}-c-{payment.AuthorizationId}", payment.ProviderOrderId, ct);
        }
        catch (PaymentProviderException ex) when (ex.Failure == PaymentProviderFailure.Rejected)
        {
            payment.AbortCapture(ex.Message);
            await _payments.SaveChangesAsync(CancellationToken.None);
            throw;
        }
        catch (PaymentProviderException ex)
        {
            // Unknown or provider outage after send: record it; the next fulfil re-reads before capturing again,
            // and the capture idempotency key makes a resend harmless.
            payment.MarkOutcomeUnknown(PaymentOperation.Capture, ex.Message);
            await _payments.SaveChangesAsync(CancellationToken.None);
            throw;
        }
    }

    private async Task<OrderWithPayment> RecordCaptureAsync(Order order, OrderPayment payment, CaptureResult capture)
    {
        if (!(capture.IsCompleted || capture.IsPending))
        {
            payment.AbortCapture($"PayPal reported the capture as {capture.Status ?? "unknown"}.");
            await _payments.SaveChangesAsync(CancellationToken.None);
            throw new PaymentDeclinedException(
                $"PayPal did not take the money for order {order.Id}: capture {capture.CaptureId} is {capture.Status ?? "in an unknown state"}.");
        }

        payment.RecordCapture(capture.CaptureId, capture.Status, capture.IsCompleted, capture.Amount, capture.ProviderFee, capture.NetAmount);
        order.MarkFulfilled();
        await _payments.SaveChangesAsync(CancellationToken.None);
        _logger.LogInformation("Order {OrderId} fulfilled: capture {CaptureId} {Status} gross {Gross} fee {Fee} net {Net} {Currency}",
            order.Id, capture.CaptureId, capture.Status ?? "-", payment.CapturedAmount ?? 0m, payment.ProviderFee ?? 0m, payment.NetAmount ?? 0m, payment.Currency);
        return new OrderWithPayment(order, payment);
    }

    /// <summary>Returns true when the hold had to be renewed. Throws when it is stale and cannot be renewed.</summary>
    private async Task<bool> EnsureFreshHoldAsync(Order order, OrderPayment payment, CancellationToken ct)
    {
        var snapshot = await _gateway.GetAuthorizationAsync(payment.AuthorizationId!, ct);
        payment.RecordAuthorizationStatus(snapshot.Status);

        if (snapshot.Status is "CAPTURED" && payment.ProviderOrderId is not null)
        {
            var existing = await _gateway.FindCaptureAsync(payment.ProviderOrderId, ct);
            if (existing is not null)
            {
                await RecordCaptureAsync(order, payment, existing);
                return false;
            }
        }

        if (snapshot.Status is "PENDING")
        {
            throw new PaymentConflictException(
                $"PayPal has not confirmed the hold for order {order.Id} yet (authorization {snapshot.AuthorizationId} is PENDING). Retry fulfilment later.");
        }

        if (!IsStale(payment, snapshot))
        {
            return false;
        }

        await RenewHoldAsync(order, payment, snapshot, null, ct);
        return true;
    }

    private bool IsStale(OrderPayment payment, AuthorizationSnapshot snapshot)
    {
        var now = _clock();
        var placedAt = snapshot.CreatedAt ?? payment.AuthorizedAt;
        return !snapshot.IsUsableHold
            || (snapshot.ExpiresAt is not null && snapshot.ExpiresAt <= now)
            || (placedAt is not null && now - placedAt.Value > HonorPeriod);
    }

    private async Task RenewHoldAsync(Order order, OrderPayment payment, AuthorizationSnapshot snapshot, string? captureError, CancellationToken ct)
    {
        var now = _clock();
        var original = payment.OriginalAuthorizationAt ?? snapshot.CreatedAt ?? payment.AuthorizedAt ?? now;
        string? refusal = null;

        if (snapshot.Status is "VOIDED" or "DENIED" or "CAPTURED")
        {
            refusal = $"the hold is {snapshot.Status}";
        }
        else if (now - original >= RenewalWindow)
        {
            refusal = $"it was first placed {original:u}, more than {RenewalWindow.TotalDays:0} days ago, so PayPal no longer allows renewing it";
        }
        else
        {
            try
            {
                var renewed = await _gateway.ReauthorizeAsync(snapshot.AuthorizationId, payment.Amount, payment.Currency,
                    $"{payment.Reference}-r{payment.ReauthorizationCount + 1}", ct);
                payment.RecordReauthorization(renewed.AuthorizationId, renewed.Status, renewed.CreatedAt, renewed.ExpiresAt);
                await _payments.SaveChangesAsync(CancellationToken.None);
                _logger.LogWarning("Order {OrderId}: stale hold {OldAuthorizationId} renewed as {AuthorizationId} ({Status})",
                    order.Id, snapshot.AuthorizationId, renewed.AuthorizationId, renewed.Status ?? "-");
                if (renewed.IsUsableHold)
                {
                    return;
                }
                refusal = $"PayPal returned the renewed hold as {renewed.Status ?? "unknown"}";
            }
            catch (PaymentProviderException ex) when (ex.Failure == PaymentProviderFailure.Rejected)
            {
                refusal = $"PayPal refused to renew it: {ex.Message}";
            }
        }

        var reason =
            $"Cannot fulfil order {order.Id}: its payment hold (authorization {snapshot.AuthorizationId}, status {snapshot.Status ?? "unknown"}) " +
            $"has expired and cannot be renewed — {refusal}." +
            (captureError is null ? "" : $" Capture error: {captureError}.") +
            $" No money was taken. Ask the shopper to pay again (POST /api/orders/{order.Id}/pay) and then retry fulfilment, or cancel the order.";
        payment.MarkAuthorizationExpired(reason);
        order.ReturnToAwaitingPayment();
        await _payments.SaveChangesAsync(CancellationToken.None);
        _logger.LogWarning("Order {OrderId}: hold {AuthorizationId} not renewable: {Refusal}", order.Id, snapshot.AuthorizationId, refusal);
        throw new AuthorizationNotRenewableException(reason);
    }

    // ---------------------------------------------------------------- cancel (void)

    /// <summary>Operator action before fulfilment: releases the held funds so no money ever moves.</summary>
    public async Task<OrderWithPayment> CancelAsync(int orderId, CancellationToken ct)
    {
        await using var claim = await _claims.AcquireAsync($"settle:{orderId}", OperationLease,
            "A fulfilment or cancellation of this order is already in progress. Retry shortly to see its result.", ct);

        var order = await _orders.FirstOrDefaultAsync(new OrderWithItemsByIdSpec(orderId), ct)
            ?? throw new ResourceNotFoundException($"Order {orderId} was not found.");
        var payment = await _payments.FirstOrDefaultAsync(new OrderPaymentByOrderIdSpec(orderId), ct);

        if (order.Status == OrderStatus.Cancelled)
        {
            return new OrderWithPayment(order, payment);
        }
        if (order.Status == OrderStatus.Fulfilled || payment?.IsCaptured == true)
        {
            throw new PaymentConflictException(
                $"Order {orderId} has been fulfilled and its payment captured; return the money with POST /api/orders/{orderId}/refunds instead.");
        }

        if (payment is not null && payment.Status is PaymentStatus.OutcomeUnknown or PaymentStatus.Authorizing
            && payment.PendingOperation is null or PaymentOperation.Authorize)
        {
            if (payment.ProviderOrderId is null)
            {
                throw new PaymentConflictException(
                    $"The outcome of the last payment attempt for order {orderId} is unknown. Ask the shopper to repeat the payment request to settle it, then cancel.");
            }
            var settled = await _gateway.FindAuthorizationAsync(payment.ProviderOrderId, ct);
            if (settled.AuthorizationId is not null && settled.Outcome is AuthorizationOutcome.Authorized or AuthorizationOutcome.Pending)
            {
                payment.RecordAuthorization(settled.AuthorizationId, settled.AuthorizationStatus,
                    settled.Outcome == AuthorizationOutcome.Authorized, settled.Outcome == AuthorizationOutcome.Pending,
                    settled.CreatedAt, settled.ExpiresAt);
            }
            else if (settled.Outcome != AuthorizationOutcome.Unknown)
            {
                payment.MarkDeclined(settled.Detail ?? "No hold was placed.");
            }
            else
            {
                throw new PaymentConflictException(
                    $"The outcome of the last payment attempt for order {orderId} is still unknown at PayPal; retry the cancellation later.");
            }
        }

        var holdsFunds = payment is not null && payment.AuthorizationId is not null
            && (payment.HoldsFunds || payment.Status == PaymentStatus.Voiding
                || payment is { Status: PaymentStatus.OutcomeUnknown, PendingOperation: PaymentOperation.Void or PaymentOperation.Capture or PaymentOperation.Reauthorize });

        if (!holdsFunds)
        {
            order.MarkCancelled();
            await _orders.SaveChangesAsync(CancellationToken.None);
            return new OrderWithPayment(order, payment);
        }

        if (payment!.Status != PaymentStatus.Voiding)
        {
            payment.BeginVoid();
            await _payments.SaveChangesAsync(ct);
        }

        AuthorizationSnapshot result;
        try
        {
            result = await _gateway.VoidAsync(payment.AuthorizationId!, $"{payment.Reference}-v-{payment.AuthorizationId}", ct);
        }
        catch (PaymentProviderException ex) when (ex.Failure == PaymentProviderFailure.Rejected)
        {
            // Refused: find out why from the hold itself.
            var snapshot = await _gateway.GetAuthorizationAsync(payment.AuthorizationId!, ct);
            if (snapshot.Status is "CAPTURED" or "PARTIALLY_CAPTURED")
            {
                payment.AbortVoid(ex.Message);
                await _payments.SaveChangesAsync(CancellationToken.None);
                throw new PaymentConflictException($"Order {orderId}'s hold has already been captured; refund it instead.");
            }
            if (snapshot.IsUsableHold)
            {
                payment.AbortVoid(ex.Message);
                await _payments.SaveChangesAsync(CancellationToken.None);
                throw;
            }
            result = snapshot; // VOIDED, DENIED or expired: the funds are no longer held
        }
        catch (PaymentProviderException ex)
        {
            payment.MarkOutcomeUnknown(PaymentOperation.Void, ex.Message);
            await _payments.SaveChangesAsync(CancellationToken.None);
            throw;
        }

        payment.RecordVoided(result.Status);
        order.MarkCancelled();
        await _payments.SaveChangesAsync(CancellationToken.None);
        _logger.LogInformation("Order {OrderId} cancelled; hold {AuthorizationId} released ({Status})", orderId, payment.AuthorizationId ?? "-", result.Status ?? "-");
        return new OrderWithPayment(order, payment);
    }

    // ---------------------------------------------------------------- refunds

    /// <summary>
    /// Returns captured money, in full (<paramref name="amount"/> null) or in part. The caller's idempotency key makes a
    /// repeat harmless: the same key returns the same refund; a different key is a separate refund.
    /// </summary>
    public async Task<RefundOutcome> RefundAsync(string buyerId, int orderId, decimal? amount, string idempotencyKey, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey) || !RefundKeyPattern.IsMatch(idempotencyKey))
        {
            throw new PaymentValidationException("idempotencyKey is required: 1-64 characters of letters, digits, '-' or '_'.");
        }
        if (amount is not null)
        {
            CurrencyRules.EnsureValidAmount(amount.Value, _gateway.Currency, "Refund amount");
        }

        // One refund per order at a time, so the refundable balance check below cannot race another refund.
        await using var claim = await _claims.AcquireAsync($"refund:{orderId}", OperationLease,
            "Another refund for this order is being processed. Retry shortly.", ct);

        var order = await LoadOwnedOrderAsync(buyerId, orderId, ct);
        var payment = await _payments.FirstOrDefaultAsync(new OrderPaymentByOrderIdSpec(orderId), ct);
        if (payment is null || !payment.IsCaptured || payment.CaptureId is null)
        {
            throw new PaymentConflictException(
                $"Order {orderId} has not been fulfilled, so no money has been taken. A refund is only possible after fulfilment.");
        }

        var refund = payment.FindRefund(idempotencyKey);
        if (refund is not null)
        {
            if (amount is not null && amount.Value != refund.Amount)
            {
                throw new PaymentConflictException(
                    $"idempotencyKey '{idempotencyKey}' was already used for a refund of {refund.Amount} {refund.Currency}; use a new key for a different refund.");
            }
            if (refund.State is not (RefundState.Requested or RefundState.OutcomeUnknown))
            {
                return new RefundOutcome(order, payment, refund, Created: false);
            }
            // The earlier attempt's outcome is unknown: resend with the same provider key, which settles it.
        }
        else
        {
            var refundable = payment.RefundableAmount;
            var toRefund = amount ?? refundable;
            if (refundable <= 0)
            {
                throw new PaymentConflictException($"Order {orderId} has been refunded in full; nothing is left to refund.");
            }
            if (toRefund > refundable)
            {
                throw new PaymentValidationException(
                    $"Refund amount {toRefund} {payment.Currency} exceeds what is left to refund ({refundable} {payment.Currency}).");
            }
            refund = payment.RequestRefund(idempotencyKey, toRefund);
            await _payments.SaveChangesAsync(ct);
        }

        RefundResult result;
        try
        {
            result = await _gateway.RefundAsync(payment.CaptureId, refund.Amount, refund.Currency,
                $"{payment.Reference}-rf-{idempotencyKey}", $"rf-{idempotencyKey}", payment.ProviderOrderId, ct);
        }
        catch (PaymentProviderException ex) when (ex.Failure == PaymentProviderFailure.Rejected)
        {
            payment.RecordRefundFailed(refund, ex.Message);
            await _payments.SaveChangesAsync(CancellationToken.None);
            throw;
        }
        catch (PaymentProviderException ex)
        {
            // May have landed: keep the amount reserved; repeating the request with the same key settles it.
            payment.RecordRefundUnknown(refund);
            await _payments.SaveChangesAsync(CancellationToken.None);
            _logger.LogWarning("Refund {Key} for order {OrderId} has an unknown outcome: {Message}", idempotencyKey, orderId, ex.Message);
            throw;
        }

        var state = result.IsCompleted ? RefundState.Completed : result.IsPending ? RefundState.Pending : RefundState.Failed;
        payment.RecordRefund(refund, result.RefundId, result.Status, result.Amount, state,
            state == RefundState.Failed ? $"PayPal reported the refund as {result.Status}." : null);
        await _payments.SaveChangesAsync(CancellationToken.None);
        _logger.LogInformation("Order {OrderId} refund {RefundId} {Status} for {Amount} {Currency}",
            orderId, result.RefundId, result.Status ?? "-", refund.Amount, refund.Currency);
        return new RefundOutcome(order, payment, refund, Created: true);
    }

    // ---------------------------------------------------------------- helpers

    private async Task<Order> LoadOwnedOrderAsync(string buyerId, int orderId, CancellationToken ct)
    {
        var order = await _orders.FirstOrDefaultAsync(new OrderWithItemsByIdSpec(orderId), ct);
        if (order is null || order.BuyerId != buyerId)
        {
            // Never reveal that another shopper's order exists.
            throw new ResourceNotFoundException($"Order {orderId} was not found.");
        }
        return order;
    }
}

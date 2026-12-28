using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using PayPalServerSdk;
using PayPalServerSdk.Errors;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;
using PayPalServerSdk.Requests.Orders;
using PayPalServerSdk.Requests.Payments;
using ShopOrder = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Order;
using PpOrder = PayPalServerSdk.Models.Order;
using PpMoney = PayPalServerSdk.Models.Money;
using OrderStatus = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.OrderStatus;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class PayRequest
{
    /// <summary>A card saved via /api/payment-methods. Mutually exclusive with <see cref="Card"/>.</summary>
    public string? PaymentMethodId { get; set; }
    public CardInput? Card { get; set; }
    public override string ToString() => "PayRequest(redacted)";
}
public record RefundRequestBody(string? IdempotencyKey, decimal? Amount, string? Reason);
public record RefundResult(string RefundId, string Status, decimal Amount, decimal RefundedTotal, decimal RemainingRefundable, bool Replayed, bool AmountMismatch);

/// <summary>Authorize at checkout, capture at fulfilment, void on cancel, refund after - against PayPal.</summary>
public class OrderPaymentService
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);
    private const int AuthorizationValidDays = 29; // PayPal authorization lifetime
    private const int HonorPeriodDays = 3;         // funds guaranteed only inside this window
    private readonly CatalogContext _db;
    private readonly PayPalServerSdkClient _paypal;
    private readonly PayPalSettings _settings;
    private readonly KeyedLocks _locks;
    private readonly PaymentMethodService _methods;
    private readonly CheckoutService _checkout;
    private readonly ILogger<OrderPaymentService> _log;

    public OrderPaymentService(CatalogContext db, PayPalServerSdkClient paypal, PayPalSettings settings, KeyedLocks locks,
        PaymentMethodService methods, CheckoutService checkout, ILogger<OrderPaymentService> log)
    {
        _db = db; _paypal = paypal; _settings = settings; _locks = locks; _methods = methods; _checkout = checkout; _log = log;
    }

    // ---------------------------------------------------------------- shared
    private async Task<ShopOrder> LoadOrderAsync(int orderId, string? ownerOrNull, CancellationToken ct)
    {
        var order = await _db.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId, ct);
        // Another shopper's order is indistinguishable from a missing one.
        if (order is null || (ownerOrNull is not null && order.BuyerId != ownerOrNull)) throw PaymentProblem.NotFound("Order");
        return order;
    }

    private Task<OrderPayment?> LoadPaymentAsync(int orderId, CancellationToken ct) =>
        _db.OrderPayments.Include(p => p.Refunds).FirstOrDefaultAsync(p => p.OrderId == orderId, ct);

    private async Task<T> Locked<T>(int orderId, Func<CancellationToken, Task<T>> body)
    {
        // A write runs on its own budget so a caller that hangs up cannot cut a call PayPal is already carrying out.
        using var cts = new CancellationTokenSource(Budget);
        return await _locks.RunAsync("order:" + orderId, () => body(cts.Token));
    }

    private OrderView View(ShopOrder o, OrderPayment? p) =>
        _checkout.ToView(o, p ?? new OrderPayment { OrderId = o.Id, Currency = _settings.Currency!, Amount = o.Total() });

    private static decimal Round(decimal v) => Math.Round(v, 2, MidpointRounding.AwayFromZero);

    private PpMoney Money(decimal v) => new() { CurrencyCode = _settings.Currency!, Value = PayPalGateway.Money(v) };

    private static IEnumerable<AuthorizationWithAdditionalData> Authorizations(IEnumerable<PurchaseUnit>? units) =>
        units?.SelectMany(u => u.Payments?.Authorizations ?? Array.Empty<AuthorizationWithAdditionalData>())
        ?? Enumerable.Empty<AuthorizationWithAdditionalData>();

    // ------------------------------------------------------------------- pay
    public Task<OrderView> PayAsync(string buyerId, int orderId, PayRequest request) => Locked(orderId, async ct =>
    {
        var hasSaved = !string.IsNullOrWhiteSpace(request.PaymentMethodId);
        if (hasSaved == (request.Card is not null))
            throw PaymentProblem.Invalid("Provide either 'card' or 'paymentMethodId' (exactly one).");
        request.Card?.Validate();

        var order = await LoadOrderAsync(orderId, buyerId, ct);
        var pay = await LoadPaymentAsync(orderId, ct);
        if (pay?.AuthorizationId is not null) return View(order, pay); // double click: already authorized, same success
        if (order.Status != OrderStatus.AwaitingPayment)
            throw PaymentProblem.Conflict("order_not_payable", $"Order is {order.Status}; only an order awaiting payment can be paid.");

        string? vaultId = null;
        if (hasSaved) vaultId = (await _methods.GetOwnedAsync(buyerId, request.PaymentMethodId!, ct)).PayPalTokenId;

        var total = Round(order.Total());
        if (total <= 0) throw PaymentProblem.Invalid("Order total must be positive.");
        if (pay is null)
        {
            pay = new OrderPayment { OrderId = orderId, BuyerId = buyerId, Currency = _settings.Currency!, Amount = total };
            _db.OrderPayments.Add(pay);
            await _db.SaveChangesAsync(ct);
        }
        pay.Amount = total;

        // 1. the PayPal order (no payment source: a valid card on authorize stands in for shopper approval)
        if (pay.PayPalOrderId is null)
        {
            var created = await Call<PpOrder, CreateOrderError>("CreateOrder", () => _paypal.Orders.CreateOrder(new PayPalServerSdk.Requests.Orders.CreateOrderRequest
            {
                PayPalRequestId = $"eshop-{pay.Reference}-create-{pay.PayAttempt}",
                Body = new OrderRequest
                {
                    Intent = CheckoutPaymentIntent.Authorize,
                    PurchaseUnits = new[]
                    {
                        new PurchaseUnitRequest
                        {
                            ReferenceId = "default",
                            InvoiceId = $"ESHOP-{orderId}-{pay.Reference}-A{pay.PayAttempt}",
                            CustomId = $"eshop-order-{orderId}",
                            Amount = new AmountWithBreakdown { CurrencyCode = _settings.Currency!, Value = PayPalGateway.Money(total) }
                        }
                    }
                }
            }, cancellationToken: ct), e => e.TryGetError(out var x) ? x : null);
            pay.PayPalOrderId = created.Id;
            await _db.SaveChangesAsync(ct);
        }

        // 2. authorize with the card (hold only, nothing is taken)
        var card = vaultId is not null
            ? new CardRequest { VaultId = vaultId }
            : new CardRequest
            {
                Number = request.Card!.Number,
                Expiry = request.Card.Expiry,
                SecurityCode = request.Card.SecurityCode,
                Name = request.Card.Name,
                BillingAddress = request.Card.BillingAddress is null ? null : new PayPalServerSdk.Models.Address
                {
                    AddressLine1 = request.Card.BillingAddress.AddressLine1,
                    AddressLine2 = request.Card.BillingAddress.AddressLine2,
                    AdminArea2 = request.Card.BillingAddress.City,
                    AdminArea1 = request.Card.BillingAddress.State,
                    PostalCode = request.Card.BillingAddress.PostalCode,
                    CountryCode = request.Card.BillingAddress.CountryCode ?? "US"
                }
            };

        OrderAuthorizeResponse? auth = null;
        AuthorizationWithAdditionalData? authorization = null;
        try
        {
            auth = await Call<OrderAuthorizeResponse, AuthorizeOrderError>("AuthorizeOrder", () => _paypal.Orders.AuthorizeOrder(new AuthorizeOrderRequest
            {
                Id = pay.PayPalOrderId!,
                PayPalRequestId = $"eshop-{pay.Reference}-auth-{pay.PayAttempt}",
                Prefer = "return=representation",
                Body = new OrderAuthorizeRequest { PaymentSource = new OrderAuthorizeRequestPaymentSource { Card = card } }
            }, cancellationToken: ct), e => e.TryGetError(out var x) ? x : null);
        }
        catch (PayPalCallException ex) when (ex.OutcomeUnknown || ex.HasIssue("ALREADY_AUTHORIZED"))
        {
            // Settle against PayPal's own record of this order.
            var found = await Call<PpOrder, GetOrderError>("GetOrder", () => _paypal.Orders.GetOrder(new GetOrderRequest { Id = pay.PayPalOrderId! }, cancellationToken: ct),
                e => e.TryGetError(out var x) ? x : null);
            authorization = Authorizations(found.PurchaseUnits).FirstOrDefault(a => a.Id is not null);
            if (authorization is null)
                throw new PaymentProblem(504, "outcome_unknown", "PayPal did not confirm the authorization. Repeat the request to settle it.", ex);
        }
        catch (PayPalCallException ex)
        {
            await RecordDeclineAsync(pay, ex.Issues, ct);
            throw new PaymentProblem(402, "payment_declined",
                "PayPal declined the payment" + (ex.Issues.Count > 0 ? $" ({string.Join(", ", ex.Issues)})" : "") + ". The order is still awaiting payment.", ex);
        }

        if (authorization is null)
        {
            if (auth!.Status == PayPalServerSdk.Models.Enums.OrderStatus.PayerActionRequired)
            {
                await RecordDeclineAsync(pay, new[] { "PAYER_ACTION_REQUIRED" }, ct);
                throw new PaymentProblem(402, "payer_action_required", "PayPal requires the shopper to approve this card payment in a browser (3-D Secure); that is not supported.");
            }
            authorization = Authorizations(auth.PurchaseUnits).FirstOrDefault(a => a.Id is not null);
            if (authorization is null || auth.Status != PayPalServerSdk.Models.Enums.OrderStatus.Completed)
            {
                await RecordDeclineAsync(pay, new[] { "NO_AUTHORIZATION:" + auth.Status?.Value }, ct);
                throw new PaymentProblem(402, "payment_declined", $"PayPal did not authorize the payment (status {auth.Status?.Value ?? "unknown"}).");
            }
        }

        var held = PayPalGateway.ParseMoney(authorization.Amount?.Value);
        if (held != total || !string.Equals(authorization.Amount?.CurrencyCode, _settings.Currency, StringComparison.OrdinalIgnoreCase))
        {
            // The hold must equal the order total to the cent; anything else is released immediately.
            await TryVoidAsync(authorization.Id!, $"eshop-{pay.Reference}-void-mismatch-{pay.PayAttempt}", ct);
            await RecordDeclineAsync(pay, new[] { "AMOUNT_MISMATCH" }, ct);
            throw new PaymentProblem(502, "amount_mismatch", "PayPal's hold did not match the order total and was released.");
        }
        if (authorization.Status == AuthorizationStatus.Denied)
        {
            await RecordDeclineAsync(pay, new[] { "AUTHORIZATION_DENIED" }, ct);
            throw new PaymentProblem(402, "payment_declined", "PayPal denied the authorization.");
        }

        pay.AuthorizationId = authorization.Id;
        pay.AuthorizationStatus = authorization.Status?.Value ?? "CREATED";
        pay.AuthorizationExpiresAt = ParseTime(authorization.ExpirationTime);
        pay.PayPalOrderStatus = auth?.Status?.Value ?? "COMPLETED";
        pay.CardBrand = auth?.PaymentSource?.Card?.Brand?.Value;
        pay.CardLast4 = auth?.PaymentSource?.Card?.LastDigits ?? (vaultId is null ? request.Card!.Number![^4..] : null);
        pay.LastError = null;
        order.SetStatus(OrderStatus.Authorized);
        await _db.SaveChangesAsync(ct);
        _log.LogInformation("Order {OrderId} authorized: paypalOrder={PayPalOrderId} authorization={AuthorizationId}", orderId, pay.PayPalOrderId, pay.AuthorizationId);
        return View(order, pay);
    });

    private async Task RecordDeclineAsync(OrderPayment pay, IEnumerable<string> issues, CancellationToken ct)
    {
        // A request id replays its decline, so the retry needs a fresh PayPal order and fresh keys.
        pay.LastError = string.Join(",", issues);
        if (pay.LastError.Length > 450) pay.LastError = pay.LastError[..450];
        pay.PayPalOrderId = null;
        pay.PayAttempt++;
        await _db.SaveChangesAsync(ct);
    }

    private async Task TryVoidAsync(string authorizationId, string key, CancellationToken ct)
    {
        try
        {
            await Call<PaymentAuthorization, VoidPaymentError>("VoidPayment", () => _paypal.Payments.VoidPayment(
                new VoidPaymentRequest { AuthorizationId = authorizationId, PayPalRequestId = key }, cancellationToken: ct),
                e => e.TryGetError(out var x) ? x : null);
        }
        catch (PayPalCallException ex) { _log.LogError(ex, "Could not release mismatched authorization {AuthorizationId}", authorizationId); }
    }

    // ----------------------------------------------------------------- fulfil
    public Task<OrderView> FulfilAsync(int orderId) => Locked(orderId, async ct =>
    {
        var order = await LoadOrderAsync(orderId, null, ct);
        var pay = await LoadPaymentAsync(orderId, ct);
        if (pay?.CaptureId is not null) return View(order, pay); // already fulfilled: same success
        if (order.Status == OrderStatus.Cancelled) throw PaymentProblem.Conflict("order_cancelled", "Order is cancelled and cannot be fulfilled.");
        if (pay?.AuthorizationId is null || order.Status != OrderStatus.Authorized)
            throw PaymentProblem.Conflict("order_not_authorized", $"Order is {order.Status}; only an authorized (paid) order can be fulfilled.");

        // Renew a stale hold before taking the money.
        var current = await Call<PaymentAuthorization, GetAuthorizedPaymentError>("GetAuthorizedPayment",
            () => _paypal.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = pay.AuthorizationId }, cancellationToken: ct),
            e => e.TryGetError(out var x) ? x : null);
        if (current.Status == AuthorizationStatus.Voided)
            throw NotRenewable("the authorization was voided at PayPal");
        pay.AuthorizationStatus = current.Status?.Value ?? pay.AuthorizationStatus;
        var expires = ParseTime(current.ExpirationTime) ?? pay.AuthorizationExpiresAt;
        if (expires is { } e1 && e1 <= DateTimeOffset.UtcNow.AddMinutes(1))
            await ReauthorizeAsync(pay, orderId, ct); // past its end: it must be renewed or the operator is told
        else if (expires is { } e2 && e2 - DateTimeOffset.UtcNow < TimeSpan.FromDays(AuthorizationValidDays - HonorPeriodDays))
        {
            // Older than the 3-day honor period: PayPal no longer guarantees the funds, so renew proactively.
            // A refusal here is not fatal - the capture itself decides.
            try { await ReauthorizeAsync(pay, orderId, ct); }
            catch (PaymentProblem p) { _log.LogInformation("Proactive reauthorization for order {OrderId} skipped: {Message}", orderId, p.Message); }
        }

        CapturedPayment captured;
        try
        {
            captured = await CaptureAsync(pay, orderId, ct);
        }
        catch (PayPalCallException ex) when (!ex.OutcomeUnknown && (ex.HasIssue("EXPIRED") || ex.HasIssue("AUTHORIZATION_VOIDED")))
        {
            // Went stale between the check and the capture: renew once, then capture.
            await ReauthorizeAsync(pay, orderId, ct);
            captured = await CaptureAsync(pay, orderId, ct);
        }
        catch (PayPalCallException ex)
        {
            throw new PaymentProblem(ex.StatusCode is System.Net.HttpStatusCode.Conflict or System.Net.HttpStatusCode.UnprocessableEntity ? 409 : 502, "capture_failed",
                "PayPal could not take the payment" + (ex.Issues.Count > 0 ? $" ({string.Join(", ", ex.Issues)})" : "") + ".", ex);
        }

        if (captured.Status == CaptureStatus.Declined || captured.Status == CaptureStatus.Failed)
            throw new PaymentProblem(402, "capture_declined", $"PayPal did not take the payment (capture {captured.Status.Value}).");

        var gross = PayPalGateway.ParseMoney(captured.Amount?.Value) ?? pay.Amount;
        var breakdown = captured.SellerReceivableBreakdown;
        if (breakdown?.PaypalFee is null && captured.Id is not null)
        {
            // minimal responses leave out the breakdown: read the capture
            var full = await Call<CapturedPayment, GetCapturedPaymentError>("GetCapturedPayment",
                () => _paypal.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = captured.Id }, cancellationToken: ct),
                e => e.TryGetError(out var x) ? x : null);
            breakdown = full.SellerReceivableBreakdown ?? breakdown;
        }
        pay.CaptureId = captured.Id;
        pay.CaptureStatus = captured.Status?.Value;
        pay.CapturedAmount = gross;
        pay.PayPalFee = PayPalGateway.ParseMoney(breakdown?.PaypalFee?.Value);
        pay.NetAmount = PayPalGateway.ParseMoney((breakdown?.NetAmount ?? breakdown?.ReceivableAmount)?.Value);
        pay.CapturedAt = DateTimeOffset.UtcNow;
        pay.AuthorizationStatus = "CAPTURED";
        order.SetStatus(OrderStatus.Fulfilled);
        await _db.SaveChangesAsync(ct);
        _log.LogInformation("Order {OrderId} fulfilled: capture={CaptureId} amount={Amount}", orderId, pay.CaptureId, gross);
        return View(order, pay);
    });

    private static PaymentProblem NotRenewable(string why) => new(409, "authorization_not_renewable",
        $"The payment authorization can no longer be used or renewed ({why}). The money cannot be taken; cancel this order and ask the shopper to pay again.");

    private async Task ReauthorizeAsync(OrderPayment pay, int orderId, CancellationToken ct)
    {
        try
        {
            var re = await Call<PaymentAuthorization, ReauthorizePaymentError>("ReauthorizePayment", () => _paypal.Payments.ReauthorizePayment(new ReauthorizePaymentRequest
            {
                AuthorizationId = pay.AuthorizationId!,
                PayPalRequestId = $"eshop-{pay.Reference}-reauth-{pay.ReauthCount + 1}",
                Prefer = "return=representation",
                Body = new ReauthorizeRequest { Amount = Money(pay.Amount) }
            }, cancellationToken: ct), e => e.TryGetError(out var x) ? x : null);
            pay.AuthorizationId = re.Id ?? pay.AuthorizationId;
            pay.AuthorizationStatus = re.Status?.Value ?? pay.AuthorizationStatus;
            pay.AuthorizationExpiresAt = ParseTime(re.ExpirationTime) ?? pay.AuthorizationExpiresAt;
            pay.ReauthCount++;
            await _db.SaveChangesAsync(ct);
        }
        catch (PayPalCallException ex) when (!ex.OutcomeUnknown)
        {
            _log.LogWarning("Reauthorization for order {OrderId} refused: {Issues}", orderId, string.Join(",", ex.Issues));
            throw NotRenewable(ex.Issues.Count > 0 ? "PayPal refused reauthorization: " + string.Join(", ", ex.Issues) : "PayPal refused reauthorization");
        }
    }

    private async Task<CapturedPayment> CaptureAsync(OrderPayment pay, int orderId, CancellationToken ct)
    {
        var invoice = $"ESHOP-{orderId}-{pay.Reference}-CAP";
        try
        {
            return await Call<CapturedPayment, CaptureAuthorizedPaymentError>("CaptureAuthorizedPayment",
                () => _paypal.Payments.CaptureAuthorizedPayment(new CaptureAuthorizedPaymentRequest
                {
                    AuthorizationId = pay.AuthorizationId!,
                    PayPalRequestId = $"eshop-{pay.Reference}-capture",
                    Prefer = "return=representation",
                    Body = new CaptureRequest { Amount = Money(pay.Amount), InvoiceId = invoice, FinalCapture = true }
                }, cancellationToken: ct), e => e.TryGetError(out var x) ? x : null);
        }
        catch (PayPalCallException ex) when (ex.OutcomeUnknown || ex.HasIssue("ALREADY_CAPTURED"))
        {
            var found = await Call<PpOrder, GetOrderError>("GetOrder", () => _paypal.Orders.GetOrder(new GetOrderRequest { Id = pay.PayPalOrderId! }, cancellationToken: ct),
                e => e.TryGetError(out var x) ? x : null);
            var cap = found.PurchaseUnits?.SelectMany(u => u.Payments?.Captures ?? Array.Empty<OrdersCapture>()).FirstOrDefault(c => c.InvoiceId == invoice);
            if (cap is null) throw new PaymentProblem(504, "outcome_unknown", "PayPal did not confirm the capture. Repeat the request to settle it.", ex);
            return new CapturedPayment
            {
                Id = cap.Id, Status = cap.Status, Amount = cap.Amount, InvoiceId = cap.InvoiceId, SellerReceivableBreakdown = cap.SellerReceivableBreakdown
            };
        }
    }

    // ----------------------------------------------------------------- cancel
    public Task<OrderView> CancelAsync(int orderId) => Locked(orderId, async ct =>
    {
        var order = await LoadOrderAsync(orderId, null, ct);
        var pay = await LoadPaymentAsync(orderId, ct);
        if (order.Status == OrderStatus.Cancelled) return View(order, pay);
        if (pay?.CaptureId is not null || order.Status is OrderStatus.Fulfilled or OrderStatus.PartiallyRefunded or OrderStatus.Refunded)
            throw PaymentProblem.Conflict("order_already_fulfilled", "The order was already fulfilled; use a refund instead.");

        if (pay?.AuthorizationId is not null)
        {
            try
            {
                var v = await Call<PaymentAuthorization, VoidPaymentError>("VoidPayment", () => _paypal.Payments.VoidPayment(
                    new VoidPaymentRequest { AuthorizationId = pay.AuthorizationId, PayPalRequestId = $"eshop-{pay.Reference}-void" }, cancellationToken: ct),
                    e => e.TryGetError(out var x) ? x : null);
                pay.AuthorizationStatus = v.Status?.Value ?? "VOIDED";
            }
            catch (PayPalCallException ex) when (ex.OutcomeUnknown || ex.StatusCode is System.Net.HttpStatusCode.Conflict or System.Net.HttpStatusCode.UnprocessableEntity)
            {
                // Possibly already voided: PayPal's record decides.
                var now = await Call<PaymentAuthorization, GetAuthorizedPaymentError>("GetAuthorizedPayment",
                    () => _paypal.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = pay.AuthorizationId }, cancellationToken: ct),
                    e => e.TryGetError(out var x) ? x : null);
                if (now.Status != AuthorizationStatus.Voided)
                    throw new PaymentProblem(409, "void_failed", "PayPal did not release the hold" + (ex.Issues.Count > 0 ? $" ({string.Join(", ", ex.Issues)})" : "") + ".", ex);
                pay.AuthorizationStatus = "VOIDED";
            }
        }
        order.SetStatus(OrderStatus.Cancelled);
        await _db.SaveChangesAsync(ct);
        _log.LogInformation("Order {OrderId} cancelled", orderId);
        return View(order, pay);
    });

    // ----------------------------------------------------------------- refunds
    public Task<RefundResult> RefundAsync(string buyerId, int orderId, RefundRequestBody body) => Locked(orderId, async ct =>
    {
        if (string.IsNullOrWhiteSpace(body.IdempotencyKey) || body.IdempotencyKey.Length > 200)
            throw PaymentProblem.Invalid("idempotencyKey is required (max 200 chars).");
        var order = await LoadOrderAsync(orderId, buyerId, ct);
        var pay = await LoadPaymentAsync(orderId, ct);

        var again = pay?.Refunds.FirstOrDefault(r => r.IdempotencyKey == body.IdempotencyKey);
        if (again is not null)
            return new RefundResult(again.PayPalRefundId, again.Status, again.Amount, pay!.RefundedAmount, Round(pay.CapturedAmount!.Value - pay.RefundedAmount),
                true, body.Amount is { } a && Round(a) != again.Amount);

        if (pay?.CaptureId is null || pay.CapturedAmount is null)
            throw PaymentProblem.Conflict("order_not_fulfilled", "Only a fulfilled (captured) order can be refunded.");
        var remaining = Round(pay.CapturedAmount.Value - pay.RefundedAmount);
        var amount = body.Amount is { } req ? Round(req) : remaining;
        if (amount <= 0) throw PaymentProblem.Invalid(body.Amount is null ? "Nothing left to refund." : "amount must be positive.");
        if (amount > remaining)
            throw new PaymentProblem(422, "refund_exceeds_captured", $"Refund of {amount} exceeds the remaining refundable amount {remaining}.");

        var requestId = $"eshop-{pay.Reference}-refund-{PaymentMethodService.Hex(body.IdempotencyKey, 32)}";
        Refund refund;
        try
        {
            refund = await WriteRefundAsync(pay, requestId, amount, body.Reason, ct);
        }
        catch (PayPalCallException ex) when (ex.OutcomeUnknown)
        {
            // Did it land? Look for it by the key we sent, else replay the very same key once.
            var found = await Call<PpOrder, GetOrderError>("GetOrder", () => _paypal.Orders.GetOrder(new GetOrderRequest { Id = pay.PayPalOrderId! }, cancellationToken: ct),
                e => e.TryGetError(out var x) ? x : null);
            var landed = found.PurchaseUnits?.SelectMany(u => u.Payments?.Refunds ?? Array.Empty<Refund>()).FirstOrDefault(r => r.CustomId == requestId);
            try { refund = landed ?? await WriteRefundAsync(pay, requestId, amount, body.Reason, ct); }
            catch (PayPalCallException ex2) when (ex2.OutcomeUnknown)
            { throw new PaymentProblem(504, "outcome_unknown", "PayPal did not confirm the refund. Repeat the request with the same idempotencyKey.", ex2); }
        }
        catch (PayPalCallException ex)
        {
            throw new PaymentProblem(ex.StatusCode is System.Net.HttpStatusCode.Conflict or System.Net.HttpStatusCode.UnprocessableEntity ? 422 : 502, "refund_rejected",
                "PayPal rejected the refund" + (ex.Issues.Count > 0 ? $" ({string.Join(", ", ex.Issues)})" : "") + ".", ex);
        }

        if (refund.Id is null) throw new PaymentProblem(502, "paypal_error", "PayPal did not return a refund id.");
        var status = refund.Status?.Value ?? "PENDING";
        var row = new PaymentRefund { OrderPaymentId = pay.Id, IdempotencyKey = body.IdempotencyKey, PayPalRefundId = refund.Id, Status = status, Amount = amount };
        _db.PaymentRefunds.Add(row);
        pay.RefundedAmount = Round(pay.Refunds.Where(r => r.Status is not ("FAILED" or "CANCELLED")).Sum(r => r.Amount));
        order.SetStatus(pay.RefundedAmount >= pay.CapturedAmount ? OrderStatus.Refunded : OrderStatus.PartiallyRefunded);
        await _db.SaveChangesAsync(ct);
        _log.LogInformation("Order {OrderId} refund {RefundId} amount {Amount}", orderId, refund.Id, amount);
        return new RefundResult(refund.Id, status, amount, pay.RefundedAmount, Round(pay.CapturedAmount.Value - pay.RefundedAmount), false, false);
    });

    private Task<Refund> WriteRefundAsync(OrderPayment pay, string requestId, decimal amount, string? reason, CancellationToken ct) =>
        Call<Refund, RefundCapturedPaymentError>("RefundCapturedPayment", () => _paypal.Payments.RefundCapturedPayment(new RefundCapturedPaymentRequest
        {
            CaptureId = pay.CaptureId!,
            PayPalRequestId = requestId,
            Prefer = "return=representation",
            Body = new RefundRequest
            {
                Amount = Money(amount),
                CustomId = requestId,
                NoteToPayer = string.IsNullOrWhiteSpace(reason) ? null : (reason.Length > 255 ? reason[..255] : reason)
            }
        }, cancellationToken: ct), e => e.TryGetError(out var x) ? x : null);

    // ---------------------------------------------------------------- plumbing
    private Task<T> Call<T, TErr>(string op, Func<Task<T>> call, Func<TErr, Error?> body) where TErr : PayPalServerSdk.Core.ErrorResponse.ApiError =>
        PayPalGateway.Orders<T, TErr>(op, _log, call, body);

    private static DateTimeOffset? ParseTime(string? s) =>
        DateTimeOffset.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var t) ? t : null;
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using PayPalServerSdk;
using PayPalServerSdk.Errors;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;
using PayPalServerSdk.Requests.Orders;
using PayPalServerSdk.Requests.Payments;
using EshopOrder = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Order;
using EshopOrderStatus = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.OrderStatus;
using PpOrder = PayPalServerSdk.Models.Order;
using PpOrderStatus = PayPalServerSdk.Models.Enums.OrderStatus;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Authorize at pay time, capture at fulfilment, void on cancel, refund after capture.</summary>
public class PaymentService
{
    private static readonly TimeSpan HonorPeriod = TimeSpan.FromDays(3);
    private static readonly TimeSpan MaxAuthorizationAge = TimeSpan.FromDays(29);

    private readonly CatalogContext _db;
    private readonly PayPalServerSdkClient _client;
    private readonly PayPalSettings _settings;
    private readonly KeyedLock _locks;
    private readonly PaymentMethodService _methods;
    private readonly ILogger<PaymentService> _log;

    public PaymentService(CatalogContext db, PayPalServerSdkClient client, PayPalSettings settings, KeyedLock locks, PaymentMethodService methods, ILogger<PaymentService> log)
    {
        _db = db; _client = client; _settings = settings; _locks = locks; _methods = methods; _log = log;
    }

    // ---------- views ----------
    public static OrderView BuildView(EshopOrder o, OrderPayment? p, List<OrderRefund> refunds, string currency)
    {
        var live = refunds.Where(r => !IsDeadRefund(r.Status)).Sum(r => r.Amount);
        return new OrderView(
            o.Id, o.OrderDate, o.Status.ToString(), o.Total(), p?.Currency ?? currency,
            o.OrderItems.Select(i => new OrderItemView(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList(),
            p is null ? null : new PaymentView(p.PayPalOrderId, p.AuthorizationId, p.AuthorizationStatus, p.AuthorizationExpiresAt, p.CaptureId,
                p.CaptureStatus, p.CapturedAmount, p.PayPalFee, p.NetAmount, live, p.LastError),
            refunds.Select(r => new RefundView(r.PayPalRefundId, r.Status, r.Amount, r.Currency, r.CreatedAt)).ToList());
    }

    private static bool IsDeadRefund(string status) =>
        status.Equals("FAILED", StringComparison.OrdinalIgnoreCase) || status.Equals("CANCELLED", StringComparison.OrdinalIgnoreCase);

    private async Task<OrderView> ViewAsync(EshopOrder order, CancellationToken ct)
    {
        var pay = await _db.OrderPayments.FirstOrDefaultAsync(p => p.OrderId == order.Id, ct);
        var refunds = await _db.OrderRefunds.Where(r => r.OrderId == order.Id).OrderBy(r => r.Id).ToListAsync(ct);
        return BuildView(order, pay, refunds, _settings.Currency);
    }

    private async Task<EshopOrder> LoadOrderAsync(int orderId, string? buyer, CancellationToken ct) =>
        await _db.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId && (buyer == null || o.BuyerId == buyer), ct)
        ?? throw PaymentException.NotFound("Order");

    private static PayPalErrorInfo? Err(Error? e) => PayPalErrorInfo.From(e);

    // ---------- pay (authorize) ----------
    public async Task<OrderView> PayAsync(int orderId, string buyer, PayRequest? request, CancellationToken ct)
    {
        var hasCard = request?.Card is not null;
        var hasSaved = !string.IsNullOrWhiteSpace(request?.PaymentMethodId);
        if (hasCard == hasSaved)
            throw PaymentException.BadRequest("Provide either card details or paymentMethodId, not both and not neither.");
        if (hasCard) PaymentMethodService.ValidateCard(request!.Card);

        using var _ = await _locks.AcquireAsync($"order:{orderId}", ct);
        var order = await LoadOrderAsync(orderId, buyer, ct);
        var pay = await _db.OrderPayments.FirstOrDefaultAsync(p => p.OrderId == orderId, ct);

        if (order.Status != EshopOrderStatus.AwaitingPayment)
        {
            // A double-click (or retry) of a payment that already went through is the same success.
            if (pay?.AuthorizationId is not null && order.Status != EshopOrderStatus.Cancelled)
                return await ViewAsync(order, ct);
            throw PaymentException.Conflict($"Order {orderId} is {order.Status} and cannot be paid.", "order_not_payable");
        }

        var total = order.Total();
        if (total <= 0) throw PaymentException.BadRequest("Order total must be greater than zero.");

        string? vaultId = null;
        if (hasSaved) vaultId = (await _methods.RequireUsableAsync(buyer, request!.PaymentMethodId!, ct)).VaultId;

        if (pay is null)
        {
            pay = new OrderPayment { OrderId = orderId, Currency = _settings.Currency, Amount = total };
            _db.OrderPayments.Add(pay);
        }
        else { pay.Amount = total; pay.Currency = _settings.Currency; }
        pay.LastError = null;
        await _db.SaveChangesAsync(ct);

        var attempt = pay.Attempt;
        var tag = Fmt.OrderTag(orderId, order.OrderDate);
        string Key(string suffix) => Fmt.Sha($"{tag}:{attempt}:{suffix}");

        if (pay.PayPalOrderId is null)
        {
            var amountValue = Fmt.Amount(total);
            var invoiceId = Fmt.InvoiceId(orderId, order.OrderDate, attempt);
            var currency = pay.Currency;
            var created = await PayPalCall.Run<PpOrder, CreateOrderError>(_log, "CreateOrder", () => _client.Orders.CreateOrder(new CreateOrderRequest
            {
                PayPalRequestId = Key("create"),
                Body = new OrderRequest
                {
                    Intent = CheckoutPaymentIntent.Authorize,
                    PurchaseUnits =
                    [
                        new PurchaseUnitRequest
                        {
                            ReferenceId = $"order-{orderId}",
                            InvoiceId = invoiceId,
                            CustomId = invoiceId,
                            Amount = new AmountWithBreakdown { CurrencyCode = currency, Value = amountValue }
                        }
                    ]
                }
            }, cancellationToken: ct), e => e.TryGetError(out var b) ? Err(b) : null);
            if (string.IsNullOrEmpty(created.Id)) throw new PaymentException(502, "PayPal did not return an order id.", "paypal_unavailable");
            pay.PayPalOrderId = created.Id;
            pay.PayPalOrderStatus = created.Status?.Value;
            await _db.SaveChangesAsync(ct);
        }

        var card = hasCard
            ? new CardRequest
            {
                Name = request!.Card!.Name,
                Number = request.Card.Number!.Replace(" ", "").Replace("-", ""),
                Expiry = request.Card.Expiry,
                SecurityCode = request.Card.SecurityCode,
                BillingAddress = PaymentMethodService.ToAddress(request.Card.BillingAddress)
            }
            : new CardRequest { VaultId = vaultId };

        AuthorizationWithAdditionalData? authz;
        string? payerAction;
        var payPalOrderId = pay.PayPalOrderId;
        try
        {
            var auth = await PayPalCall.Run<OrderAuthorizeResponse, AuthorizeOrderError>(_log, "AuthorizeOrder", () => _client.Orders.AuthorizeOrder(new AuthorizeOrderRequest
            {
                Id = payPalOrderId,
                PayPalRequestId = Key("authorize"),
                Body = new OrderAuthorizeRequest { PaymentSource = new OrderAuthorizeRequestPaymentSource { Card = card } }
            }, cancellationToken: ct), e => e.TryGetError(out var b) ? Err(b) : null);

            authz = auth.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
            payerAction = PayerActionOf(auth.Status, auth.Links);
            pay.PayPalOrderStatus = auth.Status?.Value;
        }
        catch (PaymentException ex) when (ex.OutcomeUnknown)
        {
            // The authorize may have landed: settle against PayPal's own record before answering.
            var landed = await PayPalCall.Run<PpOrder, GetOrderError>(_log, "GetOrder", () => _client.Orders.GetOrder(new GetOrderRequest { Id = payPalOrderId }, cancellationToken: ct),
                e => e.TryGetError(out var b) ? Err(b) : null);
            authz = landed.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
            payerAction = PayerActionOf(landed.Status, landed.Links);
            if (authz is null && payerAction is null) throw;
        }
        catch (PaymentException ex)
        {
            await FailAttemptAsync(pay, ex.Message, ct);
            throw;
        }

        if (payerAction is not null)
        {
            await FailAttemptAsync(pay, $"PayPal asked for shopper approval in a browser ({payerAction}); not supported by this API.", ct);
            throw new PaymentException(422, $"PayPal requires the shopper to approve this payment in a browser ({payerAction}). This API cannot complete that step; no payment was authorized.", "payer_action_required");
        }
        if (authz?.Id is null || authz.Status != AuthorizationStatus.Created)
        {
            var why = authz?.Status?.Value ?? "no authorization returned";
            await FailAttemptAsync(pay, $"Authorization not created ({why}).", ct);
            throw new PaymentException(402, $"The card payment was not authorized ({why}).", "authorization_not_created");
        }
        var held = Fmt.ParseAmount(authz.Amount);
        if (held is null || held.Value != total)
        {
            _log.LogError("Authorized amount {Held} differs from order total {Total} for order {OrderId}", held, total, orderId);
            throw new PaymentException(500, "PayPal authorized an amount different from the order total; the hold needs operator attention.", "amount_mismatch");
        }

        pay.AuthorizationId = authz.Id;
        pay.AuthorizationStatus = authz.Status?.Value;
        pay.AuthorizedAt = Fmt.Time(authz.CreateTime) ?? DateTimeOffset.UtcNow;
        pay.AuthorizationExpiresAt = Fmt.Time(authz.ExpirationTime);
        pay.UpdatedAt = DateTimeOffset.UtcNow;
        order.SetStatus(EshopOrderStatus.Authorized);
        await _db.SaveChangesAsync(ct);
        return await ViewAsync(order, ct);
    }

    private static string? PayerActionOf(PpOrderStatus? status, IReadOnlyList<LinkDescription>? links)
    {
        if (status == PpOrderStatus.PayerActionRequired) return "status PAYER_ACTION_REQUIRED";
        var l = links?.FirstOrDefault(x => x.Rel is "payer-action" or "approve");
        return l is null ? null : $"link rel {l.Rel}";
    }

    private async Task FailAttemptAsync(OrderPayment pay, string message, CancellationToken ct)
    {
        pay.Attempt++;
        pay.PayPalOrderId = null;
        pay.LastError = Trunc(message);
        pay.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
    }

    private static string Trunc(string s) => s.Length <= 900 ? s : s[..900];

    // ---------- fulfil (capture) ----------
    public async Task<OrderView> FulfilAsync(int orderId, CancellationToken ct)
    {
        using var _ = await _locks.AcquireAsync($"order:{orderId}", ct);
        var order = await LoadOrderAsync(orderId, null, ct);
        var pay = await _db.OrderPayments.FirstOrDefaultAsync(p => p.OrderId == orderId, ct);

        if (pay?.CaptureId is not null && order.Status is EshopOrderStatus.Fulfilled or EshopOrderStatus.PartiallyRefunded or EshopOrderStatus.Refunded)
            return await ViewAsync(order, ct); // already fulfilled: same success
        if (order.Status != EshopOrderStatus.Authorized || pay?.AuthorizationId is null)
            throw PaymentException.Conflict($"Order {orderId} is {order.Status}; only an authorized order can be fulfilled.", "order_not_fulfillable");

        var authId = pay.AuthorizationId;
        var auth = await PayPalCall.Run<PaymentAuthorization, GetAuthorizedPaymentError>(_log, "GetAuthorizedPayment",
            () => _client.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = authId }, cancellationToken: ct),
            e => e.TryGetError(out var b) ? Err(b) : null);

        CapturedPayment? captured = null;
        if (auth.Status == AuthorizationStatus.Captured)
        {
            captured = await RecoverCaptureAsync(pay, ct); // an earlier attempt already took the money
        }
        else if (auth.Status == AuthorizationStatus.Voided || auth.Status == AuthorizationStatus.Denied || auth.Status == AuthorizationStatus.Pending)
        {
            throw await OperatorAsync(pay, $"Authorization {authId} for order {orderId} is {auth.Status?.Value}; it cannot be captured. Cancel the order and ask the shopper to pay again.", ct);
        }

        if (captured is null)
        {
            var now = DateTimeOffset.UtcNow;
            var created = Fmt.Time(auth.CreateTime) ?? pay.AuthorizedAt ?? now;
            var expires = Fmt.Time(auth.ExpirationTime) ?? created + MaxAuthorizationAge;
            if (now >= expires || now - created > MaxAuthorizationAge)
                throw await OperatorAsync(pay, $"Authorization {authId} for order {orderId} expired on {expires:u} and can no longer be renewed. Cancel the order and ask the shopper to pay again.", ct);

            if (now - created > HonorPeriod)
                await ReauthorizeAsync(pay, auth, orderId, ct);

            captured = await CaptureAsync(order, pay, ct);
        }

        var breakdown = captured.SellerReceivableBreakdown;
        if (breakdown?.PaypalFee is null || breakdown.NetAmount is null)
        {
            var id = captured.Id!;
            var full = await PayPalCall.Run<CapturedPayment, GetCapturedPaymentError>(_log, "GetCapturedPayment",
                () => _client.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = id }, cancellationToken: ct),
                e => e.TryGetError(out var b) ? Err(b) : null);
            breakdown = full.SellerReceivableBreakdown ?? breakdown;
            captured = full;
        }

        pay.CaptureId = captured.Id;
        pay.CaptureStatus = captured.Status?.Value;
        pay.CapturedAmount = Fmt.ParseAmount(captured.Amount) ?? pay.Amount;
        pay.PayPalFee = Fmt.ParseAmount(breakdown?.PaypalFee);
        pay.NetAmount = Fmt.ParseAmount(breakdown?.NetAmount);
        pay.CapturedAt = DateTimeOffset.UtcNow;
        pay.AuthorizationStatus = AuthorizationStatus.Captured.Value;
        pay.LastError = null;
        pay.UpdatedAt = DateTimeOffset.UtcNow;
        order.SetStatus(EshopOrderStatus.Fulfilled);
        await _db.SaveChangesAsync(ct);
        return await ViewAsync(order, ct);
    }

    private async Task<PaymentException> OperatorAsync(OrderPayment pay, string message, CancellationToken ct)
    {
        pay.LastError = Trunc(message);
        pay.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
        _log.LogWarning("Operator action needed: {Message}", message);
        return new PaymentException(409, message, "authorization_unusable");
    }

    private async Task ReauthorizeAsync(OrderPayment pay, PaymentAuthorization auth, int orderId, CancellationToken ct)
    {
        var authId = pay.AuthorizationId!;
        try
        {
            var renewed = await PayPalCall.Run<PaymentAuthorization, ReauthorizePaymentError>(_log, "ReauthorizePayment", () => _client.Payments.ReauthorizePayment(new ReauthorizePaymentRequest
            {
                AuthorizationId = authId,
                PayPalRequestId = Fmt.Sha($"{authId}:reauth:{auth.UpdateTime}:{auth.ExpirationTime}")
            }, cancellationToken: ct), e => e.TryGetError(out var b) ? Err(b) : null);
            _log.LogWarning("Authorization for order {OrderId} was stale and has been renewed", orderId);
            pay.AuthorizationId = renewed.Id ?? authId;
            pay.AuthorizationStatus = renewed.Status?.Value ?? pay.AuthorizationStatus;
            pay.AuthorizationExpiresAt = Fmt.Time(renewed.ExpirationTime) ?? pay.AuthorizationExpiresAt;
            pay.UpdatedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(ct);
        }
        catch (PaymentException ex) when (!ex.OutcomeUnknown && ex.StatusCode is >= 400 and < 500)
        {
            throw await OperatorAsync(pay, $"Authorization {authId} for order {orderId} is stale and PayPal would not renew it ({ex.Message}). Cancel the order and ask the shopper to pay again.", ct);
        }
    }

    private async Task<CapturedPayment> CaptureAsync(EshopOrder order, OrderPayment pay, CancellationToken ct)
    {
        var authId = pay.AuthorizationId!;
        var currency = pay.Currency;
        var amount = pay.Amount;
        try
        {
            var cap = await PayPalCall.Run<CapturedPayment, CaptureAuthorizedPaymentError>(_log, "CaptureAuthorizedPayment", () => _client.Payments.CaptureAuthorizedPayment(new CaptureAuthorizedPaymentRequest
            {
                AuthorizationId = authId,
                PayPalRequestId = Fmt.Sha($"{Fmt.OrderTag(order.Id, order.OrderDate)}:capture"),
                Prefer = "return=representation",
                Body = new CaptureRequest { Amount = Fmt.Money(currency, amount), FinalCapture = true}
            }, cancellationToken: ct), e => e.TryGetError(out var b) ? Err(b) : null);
            if (cap.Id is null || cap.Status == CaptureStatus.Declined || cap.Status == CaptureStatus.Failed)
                throw new PaymentException(402, $"PayPal did not complete the capture ({cap.Status?.Value ?? "no id"}).", "capture_failed");
            return cap;
        }
        catch (PaymentException ex) when (ex.OutcomeUnknown || ex.PayPalStatus == 409)
        {
            return await RecoverCaptureAsync(pay, ct) ?? throw ex;
        }
        catch (PaymentException ex) when (!ex.OutcomeUnknown && ex.PayPalStatus is 400 or 403 or 422)
        {
            throw await OperatorAsync(pay, $"Capture of authorization {authId} for order {order.Id} was refused ({ex.Message}). If the authorization is stale, cancel the order and ask the shopper to pay again.", ct);
        }
    }

    /// <summary>Finds a capture PayPal already holds for this order, or null.</summary>
    private async Task<CapturedPayment?> RecoverCaptureAsync(OrderPayment pay, CancellationToken ct)
    {
        if (pay.PayPalOrderId is null) return null;
        var id = pay.PayPalOrderId;
        var o = await PayPalCall.Run<PpOrder, GetOrderError>(_log, "GetOrder", () => _client.Orders.GetOrder(new GetOrderRequest { Id = id }, cancellationToken: ct),
            e => e.TryGetError(out var b) ? Err(b) : null);
        var cap = o.PurchaseUnits?.SelectMany(u => u.Payments?.Captures ?? []).FirstOrDefault(c => c.Id is not null && c.Status != CaptureStatus.Declined && c.Status != CaptureStatus.Failed);
        if (cap?.Id is null) return null;
        var capId = cap.Id;
        return await PayPalCall.Run<CapturedPayment, GetCapturedPaymentError>(_log, "GetCapturedPayment",
            () => _client.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = capId }, cancellationToken: ct),
            e => e.TryGetError(out var b) ? Err(b) : null);
    }

    // ---------- cancel (void) ----------
    public async Task<OrderView> CancelAsync(int orderId, CancellationToken ct)
    {
        using var _ = await _locks.AcquireAsync($"order:{orderId}", ct);
        var order = await LoadOrderAsync(orderId, null, ct);
        var pay = await _db.OrderPayments.FirstOrDefaultAsync(p => p.OrderId == orderId, ct);

        if (order.Status == EshopOrderStatus.Cancelled) return await ViewAsync(order, ct);
        if (order.Status == EshopOrderStatus.AwaitingPayment)
        {
            order.SetStatus(EshopOrderStatus.Cancelled); // nothing was held
            await _db.SaveChangesAsync(ct);
            return await ViewAsync(order, ct);
        }
        if (order.Status != EshopOrderStatus.Authorized || pay?.AuthorizationId is null)
            throw PaymentException.Conflict($"Order {orderId} is {order.Status}; it was already fulfilled, use a refund instead.", "order_not_cancellable");

        var authId = pay.AuthorizationId;
        try
        {
            await PayPalCall.Run<PaymentAuthorization, VoidPaymentError>(_log, "VoidPayment",
                () => _client.Payments.VoidPayment(new VoidPaymentRequest { AuthorizationId = authId, PayPalRequestId = Fmt.Sha($"{Fmt.OrderTag(orderId, order.OrderDate)}:void") }, cancellationToken: ct),
                e => e.TryGetError(out var b) ? Err(b) : null);
        }
        catch (PaymentException ex) when (ex.OutcomeUnknown || ex.PayPalStatus is 409 or 422)
        {
            var now = await PayPalCall.Run<PaymentAuthorization, GetAuthorizedPaymentError>(_log, "GetAuthorizedPayment",
                () => _client.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = authId }, cancellationToken: ct),
                e => e.TryGetError(out var b) ? Err(b) : null);
            if (now.Status != AuthorizationStatus.Voided) throw;
        }

        pay.AuthorizationStatus = AuthorizationStatus.Voided.Value;
        pay.VoidedAt = DateTimeOffset.UtcNow;
        pay.UpdatedAt = DateTimeOffset.UtcNow;
        order.SetStatus(EshopOrderStatus.Cancelled);
        await _db.SaveChangesAsync(ct);
        return await ViewAsync(order, ct);
    }

    // ---------- refunds ----------
    public async Task<RefundResultView> RefundAsync(int orderId, string buyer, RefundOrderRequest? request, string? headerKey, CancellationToken ct)
    {
        var key = string.IsNullOrWhiteSpace(request?.IdempotencyKey) ? headerKey : request!.IdempotencyKey;
        if (string.IsNullOrWhiteSpace(key) || key.Length > 128)
            throw PaymentException.BadRequest("idempotencyKey is required (max 128 chars).");
        var requested = request?.Amount;
        if (requested is not null && (requested <= 0 || decimal.Round(requested.Value, 2) != requested))
            throw PaymentException.BadRequest("amount must be positive with at most two decimals.");

        using var _ = await _locks.AcquireAsync($"order:{orderId}", ct);
        var order = await LoadOrderAsync(orderId, buyer, ct);
        var pay = await _db.OrderPayments.FirstOrDefaultAsync(p => p.OrderId == orderId, ct);
        var keyHash = Fmt.Sha($"{Fmt.OrderTag(orderId, order.OrderDate)}:{key}");

        var existing = await _db.OrderRefunds.FirstOrDefaultAsync(r => r.OrderId == orderId && r.KeyHash == keyHash, ct);
        if (existing is not null)
        {
            if (requested is not null && requested != existing.Amount)
                throw PaymentException.Conflict("This idempotency key was already used for a refund of a different amount.", "idempotency_key_reused");
            return await RefundResultAsync(order, pay!, existing, ct);
        }

        if (pay?.CaptureId is null || order.Status is not (EshopOrderStatus.Fulfilled or EshopOrderStatus.PartiallyRefunded))
            throw PaymentException.Conflict($"Order {orderId} is {order.Status}; only a fulfilled order with a captured payment can be refunded.", "order_not_refundable");

        var captured = pay.CapturedAmount ?? pay.Amount;
        var refunded = await _db.OrderRefunds.Where(r => r.OrderId == orderId).ToListAsync(ct);
        var remaining = captured - refunded.Where(r => !IsDeadRefund(r.Status)).Sum(r => r.Amount);
        var amount = requested ?? remaining;
        if (amount <= 0) throw PaymentException.Conflict("Nothing is left to refund on this order.", "nothing_to_refund");
        if (amount > remaining) throw new PaymentException(422, $"Refund of {Fmt.Amount(amount)} exceeds the refundable balance of {Fmt.Amount(remaining)}.", "refund_exceeds_captured");

        var captureId = pay.CaptureId;
        var currency = pay.Currency;
        var payPalOrderId = pay.PayPalOrderId;
        Refund refund;
        try
        {
            refund = await PayPalCall.Run<Refund, RefundCapturedPaymentError>(_log, "RefundCapturedPayment", () => _client.Payments.RefundCapturedPayment(new RefundCapturedPaymentRequest
            {
                CaptureId = captureId,
                PayPalRequestId = keyHash,
                Prefer = "return=representation",
                Body = new RefundRequest { Amount = Fmt.Money(currency, amount), CustomId = keyHash}
            }, cancellationToken: ct), e => e.TryGetError(out var b) ? Err(b) : null);
        }
        catch (PaymentException ex) when (ex.OutcomeUnknown && payPalOrderId is not null)
        {
            var o = await PayPalCall.Run<PpOrder, GetOrderError>(_log, "GetOrder", () => _client.Orders.GetOrder(new GetOrderRequest { Id = payPalOrderId }, cancellationToken: ct),
                e => e.TryGetError(out var b) ? Err(b) : null);
            refund = o.PurchaseUnits?.SelectMany(u => u.Payments?.Refunds ?? []).FirstOrDefault(r => r.CustomId == keyHash) ?? throw ex;
        }
        if (refund.Id is null || refund.Status == RefundStatus.Failed || refund.Status == RefundStatus.Cancelled)
            throw new PaymentException(422, $"PayPal did not complete the refund ({refund.Status?.Value ?? "no id"}).", "refund_failed");

        var row = new OrderRefund
        {
            OrderId = orderId, KeyHash = keyHash, PayPalRefundId = refund.Id, Status = refund.Status?.Value ?? "PENDING",
            Amount = Fmt.ParseAmount(refund.Amount) ?? amount, Currency = pay.Currency
        };
        _db.OrderRefunds.Add(row);
        var totalRefunded = refunded.Where(r => !IsDeadRefund(r.Status)).Sum(r => r.Amount) + row.Amount;
        order.SetStatus(totalRefunded >= captured ? EshopOrderStatus.Refunded : EshopOrderStatus.PartiallyRefunded);
        pay.CaptureStatus = totalRefunded >= captured ? CaptureStatus.Refunded.Value : CaptureStatus.PartiallyRefunded.Value;
        pay.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
        return await RefundResultAsync(order, pay, row, ct);
    }

    private async Task<RefundResultView> RefundResultAsync(EshopOrder order, OrderPayment pay, OrderRefund row, CancellationToken ct)
    {
        var all = await _db.OrderRefunds.Where(r => r.OrderId == order.Id).ToListAsync(ct);
        var total = all.Where(r => !IsDeadRefund(r.Status)).Sum(r => r.Amount);
        var captured = pay.CapturedAmount ?? pay.Amount;
        return new RefundResultView(row.PayPalRefundId, order.Id, row.Status, row.Amount, row.Currency, order.Status.ToString(), total, Math.Max(0, captured - total));
    }
}

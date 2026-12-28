using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

/// <summary>
/// Orchestrates the money flows. Rules it keeps:
///  * one order is handled by one caller at a time (in-process turn-taking), and every PayPal write carries a real PayPalRequestId;
///  * a repeat, or a call that dropped after PayPal acted, is settled against PayPal's own record (find by key), never reported as a failure;
///  * writes run on their own time budget, not on the caller's abort token, and state is saved even if the caller hung up;
///  * card details are only ever passed through to PayPal.
/// </summary>
public class PaymentService : IPaymentService
{
    private static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan ReconcileBudget = TimeSpan.FromSeconds(150);
    private static readonly TimeSpan HonorPeriod = TimeSpan.FromDays(3);
    private static readonly TimeSpan MaxReauthAge = TimeSpan.FromDays(29);
    private const int MaxWindowDays = 30;
    private const int SearchPageSize = 500;
    private const int MaxPagesPerWindow = 40;

    private readonly CatalogContext _db;
    private readonly IPayPalGateway _paypal;
    private readonly PayPalOptions _settings;
    private readonly KeyedLocks _locks;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(CatalogContext db, IPayPalGateway paypal, PayPalOptions settings, KeyedLocks locks, ILogger<PaymentService> logger)
    {
        _db = db;
        _paypal = paypal;
        _settings = settings;
        _locks = locks;
        _logger = logger;
    }

    private string Currency => _settings.CurrencyCode;
    private static string Rid(Payment p, int orderId, string what) => $"eshop-{orderId}-{p.Nonce}-{what}";
    private static string Invoice(Payment p, int orderId, int attempt) => $"ESHOP-{orderId}-{p.Nonce}-{attempt}";
    private static string Fmt(decimal d) => d.ToString("0.00", CultureInfo.InvariantCulture);
    private static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

    private IQueryable<Order> Orders() => _db.Orders
        .Include(o => o.OrderItems)
        .Include(o => o.Payment!).ThenInclude(p => p.Refunds);

    private static PaymentException Map(PayPalFailure f, string what) => f.Kind switch
    {
        PayPalFailureKind.Rejected => new PaymentException(422, $"PayPal rejected {what}: {f.Detail}", string.IsNullOrEmpty(f.Issue) ? "paypal_rejected" : f.Issue!.ToLowerInvariant(), f),
        PayPalFailureKind.Unknown => new PaymentException(502, $"The outcome of {what} is unknown because PayPal did not answer. Nothing was recorded as done; repeating the same request is safe.", "outcome_unknown", f),
        _ => new PaymentException(502, $"PayPal could not process {what}: {f.Detail}", "paypal_unavailable", f)
    };

    // ===================================================================================================
    // Flow 1
    // ===================================================================================================

    public async Task<OrderView> PlaceOrderAsync(string buyerId, IReadOnlyList<OrderLineInput> lines, ShipToInput? shipTo, CancellationToken ct)
    {
        if (lines == null || lines.Count == 0) throw PaymentException.Invalid("An order needs at least one item.");
        if (lines.Count > 100) throw PaymentException.Invalid("An order may have at most 100 distinct items.");
        if (lines.Any(l => l.Quantity < 1 || l.Quantity > 1000)) throw PaymentException.Invalid("Each quantity must be between 1 and 1000.");

        var merged = lines.GroupBy(l => l.CatalogItemId).ToDictionary(g => g.Key, g => g.Sum(x => x.Quantity));
        var ids = merged.Keys.ToList();
        var catalog = await _db.CatalogItems.Where(c => ids.Contains(c.Id)).ToListAsync(ct);
        var missing = ids.Except(catalog.Select(c => c.Id)).ToList();
        if (missing.Count > 0) throw PaymentException.Invalid($"Unknown catalog item id(s): {string.Join(", ", missing)}.", "unknown_catalog_item");

        // Prices always come from the catalog, never from the caller.
        var items = catalog.OrderBy(c => c.Id).Select(c => new OrderItem(
            new CatalogItemOrdered(c.Id, c.Name, string.IsNullOrWhiteSpace(c.PictureUri) ? "none" : c.PictureUri),
            decimal.Round(c.Price, 2, MidpointRounding.AwayFromZero), merged[c.Id])).ToList();

        string Or(string? v) => string.IsNullOrWhiteSpace(v) ? "N/A" : v.Trim();
        var address = new Address(Or(shipTo?.Street), Or(shipTo?.City), shipTo?.State?.Trim() ?? "", Or(shipTo?.Country), Or(shipTo?.ZipCode));
        var order = new Order(buyerId, address, items);
        _db.Orders.Add(order);
        await _db.SaveChangesAsync(CancellationToken.None);
        _logger.LogInformation("Order {OrderId} placed ({Lines} lines)", order.Id, items.Count);
        return ToView(order);
    }

    public async Task<OrderView> PayAsync(string buyerId, int orderId, CardInput? card, string? paymentMethodId, CancellationToken ct)
    {
        var hasCard = card != null && !string.IsNullOrWhiteSpace(card.Number);
        var hasSaved = !string.IsNullOrWhiteSpace(paymentMethodId);
        if (hasCard == hasSaved) throw PaymentException.Invalid("Provide either card details or a saved paymentMethodId, not both and not neither.");
        if (hasCard) ValidateCard(card!, requireCvv: false);

        // Ownership checks first: other shoppers' orders and cards simply do not exist for the caller.
        var owned = await _db.Orders.AsNoTracking().AnyAsync(o => o.Id == orderId && o.BuyerId == buyerId, ct);
        if (!owned) throw PaymentException.NotFound("Order");
        string? vaultId = null;
        if (hasSaved)
        {
            vaultId = await _db.SavedPaymentMethods.AsNoTracking()
                .Where(s => s.BuyerId == buyerId && s.VaultId == paymentMethodId)
                .Select(s => s.VaultId).FirstOrDefaultAsync(ct);
            if (vaultId == null) throw PaymentException.NotFound("Saved card");
        }

        using var _ = await _locks.AcquireAsync($"order:{orderId}", ct);
        using var budget = new CancellationTokenSource(WriteBudget);
        var token = budget.Token;

        var order = await Orders().FirstOrDefaultAsync(o => o.Id == orderId && o.BuyerId == buyerId, token)
                    ?? throw PaymentException.NotFound("Order");

        // A double-click or repeat: the hold already exists, so that is the success. Never authorize twice.
        if (order.State is OrderState.Authorized or OrderState.Fulfilled or OrderState.PartiallyRefunded or OrderState.Refunded)
            return ToView(order);
        if (order.State == OrderState.Cancelled) throw PaymentException.Conflict("The order is cancelled and cannot be paid.", "order_cancelled");

        var total = decimal.Round(order.Total(), 2, MidpointRounding.AwayFromZero);
        if (total <= 0m) throw PaymentException.Invalid("The order total must be positive.");
        var payment = order.EnsurePayment(Currency);
        var reference = order.Id.ToString(CultureInfo.InvariantCulture);

        try
        {
            // An earlier attempt may have been cut off after PayPal placed the hold: look before writing again.
            if (payment.PayPalOrderId != null)
            {
                var existing = await _paypal.FindAuthorizationAsync(payment.PayPalOrderId, token);
                if (existing != null)
                {
                    _logger.LogWarning("Order {OrderId}: adopting authorization found at PayPal from an earlier attempt", orderId);
                    await RecordAuthorizationAsync(order, payment, existing, total, null, token);
                    return ToView(order);
                }
            }

            var attempt = payment.BeginAttempt();
            payment.SetPayPalOrder(null);
            await _db.SaveChangesAsync(CancellationToken.None);

            var payPalOrderId = await _paypal.CreateOrderAsync(Rid(payment, order.Id, $"order-{attempt}"), reference, Invoice(payment, order.Id, attempt), Fmt(total), payment.Currency, token);
            payment.SetPayPalOrder(payPalOrderId);
            await _db.SaveChangesAsync(CancellationToken.None);

            AuthorizeResult result;
            try
            {
                result = await _paypal.AuthorizeAsync(Rid(payment, order.Id, $"auth-{attempt}"), payPalOrderId, card, vaultId, token);
            }
            catch (PayPalFailure f) when (f.Kind != PayPalFailureKind.Provider || f.Status is null)
            {
                // Refused ("already authorized") or dropped: PayPal's record decides.
                AuthInfo? landed = null;
                try { landed = await _paypal.FindAuthorizationAsync(payPalOrderId, token); } catch (PayPalFailure) { }
                if (landed == null) throw;
                result = new AuthorizeResult(false, null, landed, null, null);
            }

            if (result.PayerActionRequired)
                throw new PaymentException(422, "PayPal requires the shopper to approve this payment in a browser (payer action). That round-trip is not supported by this integration.", "payer_action_required");
            if (result.Authorization == null || !(result.Authorization.Status is "CREATED" or "PENDING"))
                throw new PaymentException(422, $"PayPal did not authorize the payment (status {result.Authorization?.Status ?? result.OrderStatus ?? "none"}).", "authorization_not_granted");

            var cardDesc = result.CardBrand != null || result.CardLastDigits != null
                ? $"{result.CardBrand ?? "Card"} ending in {result.CardLastDigits}" : null;
            await RecordAuthorizationAsync(order, payment, result.Authorization, total, cardDesc, token);
            return ToView(order);
        }
        catch (PayPalFailure f)
        {
            throw Map(f, "the payment authorization");
        }
    }

    private async Task RecordAuthorizationAsync(Order order, Payment payment, AuthInfo auth, decimal total, string? cardDesc, CancellationToken token)
    {
        // The hold must equal the order total to the cent.
        if (auth.Amount != total || !string.Equals(auth.Currency, payment.Currency, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogError("Order {OrderId}: PayPal authorized {Held} {HeldCurrency} but total is {Total} {Currency}; voiding", order.Id, auth.Amount, auth.Currency, total, payment.Currency);
            try { await _paypal.VoidAsync(Rid(payment, order.Id, $"void-{auth.Id}"), auth.Id, token); } catch (PayPalFailure) { }
            throw new PaymentException(502, "PayPal authorized an amount different from the order total; the hold was released and nothing was charged.", "amount_mismatch");
        }
        payment.SetAuthorization(auth.Id, auth.Status, auth.Amount, auth.CreatedAt, auth.ExpiresAt, cardDesc);
        order.SetState(OrderState.Authorized);
        await _db.SaveChangesAsync(CancellationToken.None);
        _logger.LogInformation("Order {OrderId} authorized: authorization {AuthorizationId} status {Status}", order.Id, auth.Id, auth.Status);
    }

    public async Task<OrderView> FulfilAsync(int orderId, CancellationToken ct)
    {
        using var _ = await _locks.AcquireAsync($"order:{orderId}", ct);
        using var budget = new CancellationTokenSource(WriteBudget);
        var token = budget.Token;

        var order = await Orders().FirstOrDefaultAsync(o => o.Id == orderId, token) ?? throw PaymentException.NotFound("Order");
        if (order.State is OrderState.Fulfilled or OrderState.PartiallyRefunded or OrderState.Refunded) return ToView(order);
        if (order.State != OrderState.Authorized || order.Payment?.AuthorizationId == null)
            throw PaymentException.Conflict($"Only an order with a payment hold can be fulfilled; this order is {order.State}.", "not_authorized");

        var payment = order.Payment!;
        var total = decimal.Round(order.Total(), 2, MidpointRounding.AwayFromZero);
        var reference = order.Id.ToString(CultureInfo.InvariantCulture);

        try
        {
            CaptureInfo? capture = null;
            var auth = await _paypal.GetAuthorizationAsync(payment.AuthorizationId!, token);
            payment.SetAuthorizationStatus(auth.Status);

            if (auth.Status is "CAPTURED" or "PARTIALLY_CAPTURED")
            {
                // Money was already taken (an earlier fulfil was cut off): adopt that capture.
                capture = payment.PayPalOrderId == null ? null : await _paypal.FindCaptureAsync(payment.PayPalOrderId, token);
                if (capture == null) throw new PaymentException(409, "PayPal reports the authorization as captured but the capture could not be found; check the PayPal dashboard before retrying.", "capture_not_found");
            }
            else if (auth.Status is "VOIDED" or "DENIED" or "EXPIRED")
            {
                throw Unrenewable(order, payment, $"PayPal reports the authorization as {auth.Status}");
            }
            else
            {
                var born = auth.CreatedAt ?? payment.AuthorizedAt ?? DateTimeOffset.UtcNow;
                var age = DateTimeOffset.UtcNow - born;
                if (age > HonorPeriod && age < MaxReauthAge)
                {
                    // The hold has gone stale: renew it rather than fail the fulfilment.
                    try { await ReauthorizeAsync(order, payment, total, token); }
                    catch (PayPalFailure f) when (f.Kind == PayPalFailureKind.Rejected)
                    {
                        _logger.LogWarning("Order {OrderId}: reauthorization refused ({Issue}); will still try to capture the existing hold", orderId, f.Issue);
                    }
                }

                capture = await CaptureAsync(order, payment, total, token, allowReauth: age <= HonorPeriod);
            }

            await RecordCaptureAsync(order, payment, capture!, token);
            return ToView(order);
        }
        catch (PayPalFailure f)
        {
            throw Map(f, "the payment capture");
        }
    }

    private async Task ReauthorizeAsync(Order order, Payment payment, decimal total, CancellationToken token)
    {
        var next = payment.ReauthorizationCount + 1;
        var renewed = await _paypal.ReauthorizeAsync(Rid(payment, order.Id, $"reauth-{payment.AuthorizationId}-{next}"), payment.AuthorizationId!, Fmt(total), payment.Currency, token);
        payment.Reauthorized(renewed.Id, renewed.Status, renewed.ExpiresAt);
        await _db.SaveChangesAsync(CancellationToken.None);
        _logger.LogWarning("Order {OrderId}: stale authorization renewed, now {AuthorizationId}", order.Id, renewed.Id);
    }

    private async Task<CaptureInfo> CaptureAsync(Order order, Payment payment, decimal total, CancellationToken token, bool allowReauth)
    {
        string Key() => Rid(payment, order.Id, $"capture-{payment.AuthorizationId}");
        try
        {
            return await _paypal.CaptureAsync(Key(), payment.AuthorizationId!, Fmt(total), payment.Currency, token);
        }
        catch (PayPalFailure f) when (f.Kind != PayPalFailureKind.Provider || f.Status is null)
        {
            // Dropped or refused: PayPal's record says whether the money was taken.
            CaptureInfo? landed = null;
            if (payment.PayPalOrderId != null)
            {
                try { landed = await _paypal.FindCaptureAsync(payment.PayPalOrderId, token); } catch (PayPalFailure) { }
            }
            if (landed != null) return landed;

            if (f.Kind == PayPalFailureKind.Rejected)
            {
                if (allowReauth)
                {
                    // Rejected although the hold looked fresh: it may have lapsed. Renew once and try again.
                    try
                    {
                        await ReauthorizeAsync(order, payment, total, token);
                        return await _paypal.CaptureAsync(Key(), payment.AuthorizationId!, Fmt(total), payment.Currency, token);
                    }
                    catch (PayPalFailure) { /* fall through to the operator message */ }
                }
                throw Unrenewable(order, payment, $"PayPal refused the capture ({f.Detail})");
            }
            throw;
        }
    }

    private PaymentException Unrenewable(Order order, Payment payment, string why) =>
        new(409,
            $"Order {order.Id} cannot be fulfilled: {why}. The payment hold (authorization {payment.AuthorizationId}) can no longer be renewed or captured. " +
            $"Cancel this order (POST /api/orders/{order.Id}/cancel) and ask the shopper to place and pay for a new order; no money has been taken.",
            "authorization_not_renewable");

    private async Task RecordCaptureAsync(Order order, Payment payment, CaptureInfo capture, CancellationToken token)
    {
        if (capture.Status is "DECLINED" or "FAILED")
            throw new PaymentException(422, $"PayPal did not complete the capture (status {capture.Status}).", "capture_failed");

        var fee = capture.Fee;
        var net = capture.Net;
        if (fee == null || net == null)
        {
            try
            {
                var again = await _paypal.GetCaptureAsync(capture.Id, token);
                fee ??= again.Fee; net ??= again.Net;
            }
            catch (PayPalFailure) { /* report what PayPal gave; never invent a fee */ }
        }
        payment.SetCapture(capture.Id, capture.Status, capture.Amount, fee, net);
        payment.SetAuthorizationStatus("CAPTURED");
        order.SetState(OrderState.Fulfilled);
        await _db.SaveChangesAsync(CancellationToken.None);
        _logger.LogInformation("Order {OrderId} fulfilled: capture {CaptureId} {Status} amount {Amount} fee {Fee} net {Net}", order.Id, capture.Id, capture.Status, capture.Amount, fee, net);
    }

    public async Task<OrderView> CancelAsync(int orderId, CancellationToken ct)
    {
        using var _ = await _locks.AcquireAsync($"order:{orderId}", ct);
        using var budget = new CancellationTokenSource(WriteBudget);
        var token = budget.Token;

        var order = await Orders().FirstOrDefaultAsync(o => o.Id == orderId, token) ?? throw PaymentException.NotFound("Order");
        if (order.State == OrderState.Cancelled) return ToView(order);
        if (order.State == OrderState.AwaitingPayment)
        {
            order.SetState(OrderState.Cancelled);
            await _db.SaveChangesAsync(CancellationToken.None);
            return ToView(order);
        }
        if (order.State != OrderState.Authorized || order.Payment?.AuthorizationId == null)
            throw PaymentException.Conflict("Only an order that has not been fulfilled can be cancelled; use a refund to return a fulfilled order.", "already_fulfilled");

        var payment = order.Payment!;
        try
        {
            try
            {
                await _paypal.VoidAsync(Rid(payment, order.Id, $"void-{payment.AuthorizationId}"), payment.AuthorizationId!, token);
            }
            catch (PayPalFailure f) when (f.Kind != PayPalFailureKind.Provider || f.Status is null)
            {
                var auth = await _paypal.GetAuthorizationAsync(payment.AuthorizationId!, token);
                if (auth.Status == "VOIDED") { /* it was released already: that is the success */ }
                else if (auth.Status is "CAPTURED" or "PARTIALLY_CAPTURED")
                    throw PaymentException.Conflict("The payment was already captured at PayPal; refund it instead of cancelling.", "already_captured");
                else throw;
            }
            payment.SetVoided("VOIDED");
            order.SetState(OrderState.Cancelled);
            await _db.SaveChangesAsync(CancellationToken.None);
            _logger.LogInformation("Order {OrderId} cancelled; authorization {AuthorizationId} voided", order.Id, payment.AuthorizationId);
            return ToView(order);
        }
        catch (PayPalFailure f)
        {
            throw Map(f, "releasing the payment hold");
        }
    }

    private static readonly Regex KeyPattern = new("^[A-Za-z0-9._:-]{1,100}$", RegexOptions.Compiled);

    public async Task<RefundView> RefundAsync(string buyerId, int orderId, decimal? amount, string idempotencyKey, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey) || !KeyPattern.IsMatch(idempotencyKey))
            throw PaymentException.Invalid("idempotencyKey is required: 1-100 characters from A-Z a-z 0-9 . _ : -.", "invalid_idempotency_key");
        if (amount.HasValue && (amount.Value <= 0m || decimal.Round(amount.Value, 2) != amount.Value))
            throw PaymentException.Invalid("amount must be positive with at most two decimals.", "invalid_amount");

        if (!await _db.Orders.AsNoTracking().AnyAsync(o => o.Id == orderId && o.BuyerId == buyerId, ct))
            throw PaymentException.NotFound("Order");

        using var _ = await _locks.AcquireAsync($"order:{orderId}", ct);
        using var budget = new CancellationTokenSource(WriteBudget);
        var token = budget.Token;

        var order = await Orders().FirstOrDefaultAsync(o => o.Id == orderId && o.BuyerId == buyerId, token) ?? throw PaymentException.NotFound("Order");
        var payment = order.Payment;

        // The same key again is the same refund.
        var known = payment?.Refunds.FirstOrDefault(r => r.IdempotencyKey == idempotencyKey);
        if (known != null) return ToView(known);

        if (payment?.CaptureId == null || order.State is not (OrderState.Fulfilled or OrderState.PartiallyRefunded))
        {
            if (order.State == OrderState.Refunded)
                throw PaymentException.Unprocessable("The order has already been refunded in full.", "nothing_refundable");
            throw PaymentException.Conflict("Only a fulfilled order (money captured) can be refunded.", "not_captured");
        }

        var refundable = payment.RefundableAmount;
        var value = amount ?? refundable;
        if (value <= 0m) throw PaymentException.Unprocessable("Nothing is left to refund.", "nothing_refundable");
        if (value > refundable)
            throw PaymentException.Unprocessable($"Cannot refund {Fmt(value)} {payment.Currency}: only {Fmt(refundable)} {payment.Currency} of the {Fmt(payment.CapturedAmount ?? 0)} captured remains refundable.", "exceeds_captured");

        var keyHash = Hash($"{orderId}:{payment.Nonce}:{idempotencyKey}")[..40];
        try
        {
            RefundInfo info;
            try
            {
                info = await _paypal.RefundAsync($"eshop-{orderId}-{payment.Nonce}-refund-{keyHash}", payment.CaptureId, Fmt(value), payment.Currency, idempotencyKey, token);
            }
            catch (PayPalFailure f) when (f.Kind != PayPalFailureKind.Provider || f.Status is null)
            {
                RefundInfo? landed = null;
                if (payment.PayPalOrderId != null)
                {
                    try { landed = await _paypal.FindRefundAsync(payment.PayPalOrderId, idempotencyKey, token); } catch (PayPalFailure) { }
                }
                if (landed == null) throw;
                info = landed;
            }

            if (info.Status is "FAILED" or "CANCELLED")
                throw new PaymentException(422, $"PayPal could not complete the refund (status {info.Status}).", "refund_failed");

            var refund = payment.AddRefund(idempotencyKey, info.Id, info.Status, info.Amount);
            order.SetState(payment.RefundableAmount <= 0m ? OrderState.Refunded : OrderState.PartiallyRefunded);
            await _db.SaveChangesAsync(CancellationToken.None);
            _logger.LogInformation("Order {OrderId} refund {RefundId} {Status} amount {Amount}", orderId, info.Id, info.Status, info.Amount);
            return ToView(refund);
        }
        catch (PayPalFailure f)
        {
            throw Map(f, "the refund");
        }
    }

    public async Task<IReadOnlyList<OrderView>> GetMyOrdersAsync(string buyerId, CancellationToken ct)
    {
        var orders = await Orders().AsNoTracking().Where(o => o.BuyerId == buyerId).OrderByDescending(o => o.Id).ToListAsync(ct);
        return orders.Select(ToView).ToList();
    }

    // ===================================================================================================
    // Reconciliation
    // ===================================================================================================

    public async Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        from = from.ToUniversalTime(); to = to.ToUniversalTime();
        if (from >= to) throw PaymentException.Invalid("'from' must be earlier than 'to'.");
        if (to - from > TimeSpan.FromDays(366)) throw PaymentException.Invalid("The range may not exceed one year.");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(ReconcileBudget);
        var token = cts.Token;

        var warnings = new List<string>();
        var complete = true;
        var txns = new List<TxnInfo>();
        string? lastRefreshed = null;

        // PayPal answers at most 31 days per call, 500 rows per page: walk every window and every page.
        for (var start = from; start < to; start = start.AddDays(MaxWindowDays))
        {
            var end = start.AddDays(MaxWindowDays) < to ? start.AddDays(MaxWindowDays) : to;
            var page = 1;
            var totalPages = 1;
            try
            {
                while (page <= totalPages)
                {
                    if (page > MaxPagesPerWindow)
                    {
                        complete = false;
                        warnings.Add($"Window {start:u}..{end:u} was cut off after {MaxPagesPerWindow} pages of {SearchPageSize}; narrow the range.");
                        break;
                    }
                    var p = await _paypal.SearchTransactionsAsync(Iso(start), Iso(end), page, SearchPageSize, token);
                    txns.AddRange(p.Items);
                    lastRefreshed = p.LastRefreshed ?? lastRefreshed;
                    totalPages = Math.Max(p.TotalPages, 1);
                    page++;
                }
            }
            catch (PayPalFailure f)
            {
                complete = false;
                warnings.Add($"PayPal transactions for {start:u}..{end:u} could not be read ({f.Detail}); the report is incomplete.");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                complete = false;
                warnings.Add("The reconciliation time budget was exhausted; the report is incomplete. Narrow the range.");
                break;
            }
        }

        // eShop's side of the ledger
        var payments = await _db.Payments.AsNoTracking().Include(p => p.Refunds).ToListAsync(ct);
        var orderIdByPayment = (await _db.Orders.AsNoTracking().Where(o => o.Payment != null)
            .Select(o => new { o.Id, PaymentId = o.Payment!.Id }).ToListAsync(ct)).ToDictionary(x => x.PaymentId, x => x.Id);
        var known = new Dictionary<string, (int OrderId, string Kind)>(StringComparer.Ordinal);
        var eshopEntries = new List<EShopPaymentEntry>();
        foreach (var p in payments)
        {
            if (!orderIdByPayment.TryGetValue(p.Id, out var oid)) continue;
            if (p.CaptureId != null)
            {
                known[p.CaptureId] = (oid, "capture");
                if (p.CapturedAt is { } at && at >= from && at <= to) eshopEntries.Add(new EShopPaymentEntry(oid, "capture", p.CaptureId, p.CapturedAmount ?? 0, at));
            }
            foreach (var r in p.Refunds)
            {
                known[r.PayPalRefundId] = (oid, "refund");
                if (r.CreatedAt >= from && r.CreatedAt <= to) eshopEntries.Add(new EShopPaymentEntry(oid, "refund", r.PayPalRefundId, r.Amount, r.CreatedAt));
            }
        }
        var orderIds = (await _db.Orders.AsNoTracking().Select(o => o.Id).ToListAsync(ct)).ToHashSet();

        var matched = new List<ReconciliationEntry>();
        var paypalOnly = new List<ReconciliationEntry>();
        foreach (var t in txns.GroupBy(t => t.TransactionId ?? Guid.NewGuid().ToString()).Select(g => g.First()))
        {
            int? invoiceOrder = OrderRef(t) is { } iv && orderIds.Contains(iv) ? iv : null;
            if (t.TransactionId != null && known.TryGetValue(t.TransactionId, out var k))
                matched.Add(Entry(t, k.OrderId, "Matched", $"eShop {k.Kind} recorded for order {k.OrderId}"));
            else if (t.ReferenceId != null && known.TryGetValue(t.ReferenceId, out var k2))
                matched.Add(Entry(t, k2.OrderId, "Matched", $"references eShop {k2.Kind} of order {k2.OrderId}"));
            else if (invoiceOrder != null)
                paypalOnly.Add(Entry(t, invoiceOrder, "PayPalOnly", $"PayPal references eShop order {invoiceOrder} but eShop has no capture/refund with this id recorded"));
            else
                paypalOnly.Add(Entry(t, null, "PayPalOnly", "no eShop order references this PayPal transaction"));
        }

        var seen = txns.SelectMany(t => new[] { t.TransactionId, t.ReferenceId }).Where(s => s != null).ToHashSet();
        var eshopOnly = eshopEntries.Where(e => !seen.Contains(e.PayPalId)).OrderBy(e => e.At).ToList();

        if (lastRefreshed != null && DateTimeOffset.TryParse(lastRefreshed, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var lr) && lr < to)
            warnings.Add($"PayPal's reporting was last refreshed at {lastRefreshed}; activity after that is not listed yet, so recent eShop payments can appear as eShop-only.");

        return new ReconciliationReport(from, to, complete, warnings, lastRefreshed, txns.Count, matched, paypalOnly, eshopOnly);
    }

    private static readonly Regex InvoicePattern = new(@"^ESHOP-(\d+)-", RegexOptions.Compiled);

    /// <summary>The eShop order a PayPal transaction refers to: custom_id carries the order id, invoice_id "ESHOP-{orderId}-...".</summary>
    private static int? OrderRef(TxnInfo t)
    {
        if (int.TryParse(t.CustomField, NumberStyles.None, CultureInfo.InvariantCulture, out var c)) return c;
        var m = t.InvoiceId == null ? null : InvoicePattern.Match(t.InvoiceId);
        return m is { Success: true } && int.TryParse(m.Groups[1].Value, out var i) ? i : null;
    }

    private static string Iso(DateTimeOffset d) => d.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static ReconciliationEntry Entry(TxnInfo t, int? orderId, string match, string note) =>
        new(t.TransactionId, t.ReferenceId, t.EventCode, t.Status, t.Amount, t.Currency, t.InitiatedAt, t.InvoiceId, orderId, match, note);

    // ===================================================================================================
    // Flow 2 — saved cards
    // ===================================================================================================

    public async Task<SavedCardView> SaveCardAsync(string buyerId, CardInput card, string? idempotencyKey, CancellationToken ct)
    {
        ValidateCard(card, requireCvv: false);
        if (idempotencyKey != null && !KeyPattern.IsMatch(idempotencyKey))
            throw PaymentException.Invalid("idempotencyKey must be 1-100 characters from A-Z a-z 0-9 . _ : -.", "invalid_idempotency_key");

        var shopperRef = Hash(buyerId)[..32];
        // Same key => same vaulted card (PayPal returns the original token); no key => each save is its own card.
        var requestId = $"eshop-pm-{shopperRef}-{(idempotencyKey != null ? Hash(idempotencyKey)[..32] : Guid.NewGuid().ToString("N"))}";

        using var budget = new CancellationTokenSource(WriteBudget);
        var token = budget.Token;
        try
        {
            var vault = await _paypal.CreateVaultedCardAsync(requestId, shopperRef, card, token);
            if (vault.ApprovalRequired)
            {
                try { await _paypal.DeleteVaultedCardAsync(vault.Id, token); } catch (PayPalFailure) { }
                throw new PaymentException(422, "PayPal requires the shopper to approve saving this card in a browser. That round-trip is not supported by this integration.", "payer_action_required");
            }

            var existing = await _db.SavedPaymentMethods.FirstOrDefaultAsync(s => s.VaultId == vault.Id, CancellationToken.None);
            if (existing == null)
            {
                var digits = new string(card.Number!.Where(char.IsDigit).ToArray());
                existing = new SavedPaymentMethod(buyerId, vault.Id, vault.Brand, vault.LastDigits ?? digits[^4..], vault.Expiry ?? card.Expiry, vault.Name ?? card.Name);
                _db.SavedPaymentMethods.Add(existing);
                await _db.SaveChangesAsync(CancellationToken.None);
            }
            else if (existing.BuyerId != buyerId)
            {
                throw new PaymentException(502, "PayPal returned a card token that belongs to another shopper.", "token_conflict");
            }
            _logger.LogInformation("Saved card {PaymentMethodId} for a shopper", vault.Id);
            return ToView(existing);
        }
        catch (PayPalFailure f)
        {
            throw Map(f, "saving the card");
        }
    }

    public async Task<IReadOnlyList<SavedCardView>> GetSavedCardsAsync(string buyerId, CancellationToken ct)
    {
        var rows = await _db.SavedPaymentMethods.AsNoTracking().Where(s => s.BuyerId == buyerId).OrderBy(s => s.Id).ToListAsync(ct);
        return rows.Select(ToView).ToList();
    }

    public async Task DeleteSavedCardAsync(string buyerId, string paymentMethodId, CancellationToken ct)
    {
        using var _ = await _locks.AcquireAsync($"pm:{buyerId}", ct);
        var row = await _db.SavedPaymentMethods.FirstOrDefaultAsync(s => s.BuyerId == buyerId && s.VaultId == paymentMethodId, ct)
                  ?? throw PaymentException.NotFound("Saved card");
        using var budget = new CancellationTokenSource(WriteBudget);
        try
        {
            await _paypal.DeleteVaultedCardAsync(row.VaultId, budget.Token); // 404 counts as already gone
        }
        catch (PayPalFailure f)
        {
            throw Map(f, "removing the card");
        }
        _db.SavedPaymentMethods.Remove(row);
        await _db.SaveChangesAsync(CancellationToken.None);
        _logger.LogInformation("Deleted saved card {PaymentMethodId}", paymentMethodId);
    }

    // ===================================================================================================
    // helpers
    // ===================================================================================================

    private static readonly Regex ExpiryPattern = new(@"^\d{4}-(0[1-9]|1[0-2])$", RegexOptions.Compiled);

    private static void ValidateCard(CardInput card, bool requireCvv)
    {
        var digits = new string((card.Number ?? "").Where(c => !char.IsWhiteSpace(c) && c != '-').ToArray());
        if (digits.Length < 12 || digits.Length > 19 || !digits.All(char.IsDigit))
            throw PaymentException.Invalid("card.number must be 12-19 digits.", "invalid_card");
        if (string.IsNullOrWhiteSpace(card.Expiry) || !ExpiryPattern.IsMatch(card.Expiry))
            throw PaymentException.Invalid("card.expiry must be formatted YYYY-MM.", "invalid_card");
        if (requireCvv && string.IsNullOrWhiteSpace(card.SecurityCode))
            throw PaymentException.Invalid("card.securityCode is required.", "invalid_card");
        if (!string.IsNullOrEmpty(card.SecurityCode) && (card.SecurityCode.Length is < 3 or > 4 || !card.SecurityCode.All(char.IsDigit)))
            throw PaymentException.Invalid("card.securityCode must be 3 or 4 digits.", "invalid_card");
    }

    private static string Describe(SavedPaymentMethod s) =>
        $"{(string.IsNullOrWhiteSpace(s.Brand) ? "Card" : s.Brand)} ending in {s.LastDigits}" + (string.IsNullOrWhiteSpace(s.Expiry) ? "" : $", expires {s.Expiry}");

    private static SavedCardView ToView(SavedPaymentMethod s) =>
        new(s.VaultId, s.Brand, s.LastDigits, s.Expiry, s.NameOnCard, Describe(s), s.CreatedAt);

    private static RefundView ToView(PaymentRefund r) =>
        new(r.PayPalRefundId, r.PayPalRefundId, r.Status, r.Amount, r.IdempotencyKey, r.CreatedAt);

    private OrderView ToView(Order o)
    {
        var p = o.Payment;
        PaymentView? pv = p == null ? null : new PaymentView(
            p.PayPalOrderId, p.AuthorizationId, p.AuthorizationStatus, p.AuthorizedAmount, p.AuthorizationExpiresAt,
            p.CaptureId, p.CaptureStatus, p.CapturedAmount, p.PayPalFee, p.NetAmount,
            p.RefundedAmount, p.RefundableAmount, p.Currency, p.CardDescription,
            p.Refunds.OrderBy(r => r.Id).Select(ToView).ToList());
        return new OrderView(o.Id, o.BuyerId, o.OrderDate, o.State.ToString(), decimal.Round(o.Total(), 2), p?.Currency ?? Currency,
            o.OrderItems.Select(i => new OrderLineView(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList(), pv);
    }
}

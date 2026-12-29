using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public sealed record OrderLineInput(int CatalogItemId, int Quantity);

public sealed record PayInput(CardInput? Card, string? PaymentMethodId);

/// <summary>Order placement and the money flow: authorize, capture (fulfil), void (cancel), refund, report.</summary>
public class OrderPaymentService
{
    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly PayPalSettings _settings;
    private readonly PaymentTurns _turns;
    private readonly ILogger<OrderPaymentService> _logger;

    public OrderPaymentService(CatalogContext db, PayPalGateway paypal, IOptions<PayPalSettings> settings, PaymentTurns turns,
        ILogger<OrderPaymentService> logger)
    {
        _db = db;
        _paypal = paypal;
        _settings = settings.Value;
        _turns = turns;
        _logger = logger;
    }

    // ------------------------------------------------------------------------------------------ place order

    public async Task<OrderView> PlaceOrderAsync(string buyer, IReadOnlyList<OrderLineInput> lines, Address? shipTo, CancellationToken ct)
    {
        if (lines.Count == 0 || lines.Count > 100)
            throw new PaymentException(400, "invalid_request", "An order needs between 1 and 100 lines.");
        if (lines.Any(l => l.Quantity < 1 || l.Quantity > 1000))
            throw new PaymentException(400, "invalid_request", "Each quantity must be between 1 and 1000.");

        var ids = lines.Select(l => l.CatalogItemId).Distinct().ToList();
        var items = await _db.CatalogItems.Where(i => ids.Contains(i.Id)).ToDictionaryAsync(i => i.Id, ct);
        var missing = ids.Where(i => !items.ContainsKey(i)).ToList();
        if (missing.Count > 0)
            throw new PaymentException(422, "unknown_catalog_item", $"Unknown catalog item id(s): {string.Join(", ", missing)}.");

        var orderItems = lines.Select(l =>
        {
            var item = items[l.CatalogItemId];
            var ordered = new CatalogItemOrdered(item.Id, item.Name, string.IsNullOrEmpty(item.PictureUri) ? "none" : item.PictureUri);
            return new OrderItem(ordered, item.Price, l.Quantity);
        }).ToList();

        var order = new Order(buyer, shipTo ?? new Address("n/a", "n/a", "n/a", "n/a", "n/a"), orderItems);
        _db.Orders.Add(order);
        await _db.SaveChangesAsync(ct);

        var payment = NewPayment(order);
        _db.OrderPayments.Add(payment);
        await _db.SaveChangesAsync(ct);
        return ToView(order, payment);
    }

    private OrderPayment NewPayment(Order order) => new()
    {
        OrderId = order.Id,
        BuyerId = order.BuyerId,
        Amount = order.Total(),
        Currency = _settings.CurrencyCode,
        State = PaymentState.AwaitingPayment,
    };

    // ------------------------------------------------------------------------------------------ pay (authorize)

    public Task<OrderView> PayAsync(int orderId, string buyer, PayInput input, CancellationToken ct) =>
        _turns.Take($"order:{orderId}", () => PayCore(orderId, buyer, input, ct), ct);

    private async Task<OrderView> PayCore(int orderId, string buyer, PayInput input, CancellationToken ct)
    {
        var (order, p) = await LoadAsync(orderId, buyer, ct);

        // A repeat (double-click, retry): the hold already exists, so the request is answered with it, not repeated.
        if (p.State != PaymentState.AwaitingPayment)
        {
            if (p.State == PaymentState.Cancelled)
                throw PaymentException.Conflict("order_cancelled", "This order was cancelled and can no longer be paid.");
            if (p.State == PaymentState.Authorized && p.AuthorizationId is not null)
                await RefreshAuthorizationAsync(p, ct);
            return ToView(order, p);
        }

        if ((input.Card is null) == (input.PaymentMethodId is null))
            throw new PaymentException(400, "invalid_request", "Provide either card details or paymentMethodId, not both and not neither.");

        string? vaultId = null;
        SavedCard? saved = null;
        if (input.PaymentMethodId is not null)
        {
            saved = await _db.SavedCards.FirstOrDefaultAsync(
                c => c.PublicId == input.PaymentMethodId && c.BuyerId == buyer && !c.IsDeleted, ct)
                ?? throw PaymentException.NotFound("Saved card");
            vaultId = saved.PayPalTokenId;
        }
        else
        {
            var problem = input.Card!.Validate();
            if (problem is not null) throw new PaymentException(400, "invalid_request", problem);
        }

        var amount = order.Total();
        if (amount <= 0m)
            throw new PaymentException(422, "invalid_amount", "The order total must be greater than zero.");
        p.Amount = amount;
        p.Currency = _settings.CurrencyCode;

        // PayPal order (held by id so a retry reads back instead of creating a second one)
        if (string.IsNullOrEmpty(p.PayPalOrderId))
        {
            p.PayPalOrderId = await _paypal.CreateOrderAsync(orderId, p.AuthorizationAttempt, amount, p.Currency, ct);
            await TouchAsync(p, ct);
        }

        AuthorizeResult result;
        try
        {
            result = await _paypal.AuthorizeAsync(orderId, p.AuthorizationAttempt, p.PayPalOrderId!, input.Card, vaultId, ct);
        }
        catch (PaymentException ex) when (ex.Code == "outcome_unknown")
        {
            // The authorize may have landed: read this PayPal order back before answering.
            var (status, auth) = await _paypal.FindAuthorizationAsync(p.PayPalOrderId!, ct);
            if (auth is null || !IsLive(auth.Status))
                throw;
            result = new AuthorizeResult(false, status, null, null, auth);
        }
        catch (PaymentException ex) when (ex.StatusCode < 500)
        {
            await ResetAttemptAsync(p, ct);   // a refusal: the next try starts a fresh PayPal order with new request ids
            throw;
        }

        if (result.PayerActionRequired)
        {
            await ResetAttemptAsync(p, ct);
            throw PaymentException.Conflict("payer_action_required",
                "PayPal requires the shopper to approve this payment in a browser, which this API does not support.");
        }

        var a = result.Authorization;
        if (a is null || !IsLive(a.Status))
        {
            await ResetAttemptAsync(p, ct);
            throw new PaymentException(402, "payment_declined",
                $"PayPal did not authorize the payment (status {a?.Status ?? result.Status ?? "unknown"}).");
        }
        if (a.Amount != amount || !string.Equals(a.Currency, p.Currency, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogError("Authorization {AuthId} for order {OrderId} holds {Held} {HeldCur}, expected {Expected} {Cur}; voiding",
                a.Id, orderId, a.Amount, a.Currency, amount, p.Currency);
            try { await _paypal.VoidAsync(a.Id, ct); }
            catch (PaymentException ex) { _logger.LogError(ex, "Could not void mismatched authorization {AuthId}", a.Id); }
            await ResetAttemptAsync(p, ct);
            throw new PaymentException(502, "amount_mismatch", "PayPal held a different amount than the order total; the hold was released.");
        }

        p.State = PaymentState.Authorized;
        p.AuthorizationId = a.Id;
        p.AuthorizationStatus = a.Status;
        p.AuthorizationCreatedAt = a.CreatedAt ?? DateTimeOffset.UtcNow;
        p.AuthorizationExpiresAt = a.ExpiresAt;
        p.PaymentMethodId = saved?.PublicId;
        p.CardBrand = result.CardBrand ?? saved?.Brand;
        p.CardLastDigits = result.CardLastDigits ?? saved?.LastDigits;
        await TouchAsync(p, ct);
        _logger.LogInformation("Order {OrderId} authorized: PayPal authorization {AuthId} status {Status}", orderId, a.Id, a.Status);
        return ToView(order, p);
    }

    private static bool IsLive(string status) => status is "CREATED" or "PENDING";

    private async Task ResetAttemptAsync(OrderPayment p, CancellationToken ct)
    {
        p.AuthorizationAttempt++;
        p.PayPalOrderId = null;
        await TouchAsync(p, ct);
    }

    private async Task RefreshAuthorizationAsync(OrderPayment p, CancellationToken ct)
    {
        try
        {
            var a = await _paypal.GetAuthorizationAsync(p.AuthorizationId!, ct);
            p.AuthorizationStatus = a.Status;
            p.AuthorizationExpiresAt = a.ExpiresAt ?? p.AuthorizationExpiresAt;
            await TouchAsync(p, ct);
        }
        catch (PaymentException ex)
        {
            _logger.LogWarning(ex, "Could not refresh authorization {AuthId}", p.AuthorizationId);
        }
    }

    // ------------------------------------------------------------------------------------------ fulfil (capture)

    public Task<OrderView> FulfilAsync(int orderId, CancellationToken ct) =>
        _turns.Take($"order:{orderId}", () => FulfilCore(orderId, ct), ct);

    private async Task<OrderView> FulfilCore(int orderId, CancellationToken ct)
    {
        var (order, p) = await LoadAsync(orderId, null, ct);
        switch (p.State)
        {
            case PaymentState.Fulfilled or PaymentState.PartiallyRefunded or PaymentState.Refunded:
                return ToView(order, p);   // already captured: the record in that state is the answer
            case PaymentState.Cancelled:
                throw PaymentException.Conflict("order_cancelled", "The order was cancelled; its hold was released.");
            case PaymentState.AwaitingPayment:
                throw PaymentException.Conflict("not_paid", "The order has no payment authorization yet.");
        }

        var auth = await _paypal.GetAuthorizationAsync(p.AuthorizationId!, ct);
        p.AuthorizationStatus = auth.Status;
        p.AuthorizationExpiresAt = auth.ExpiresAt ?? p.AuthorizationExpiresAt;
        if (auth.Status == "VOIDED")
        {
            await TouchAsync(p, ct);
            throw PaymentException.Conflict("authorization_voided",
                $"PayPal authorization {auth.Id} for order {orderId} was voided and cannot be captured. Ask the shopper to pay again, or cancel the order.");
        }
        if (auth.Status == "DENIED")
            throw PaymentException.Conflict("authorization_denied", $"PayPal denied authorization {auth.Id} for order {orderId}.");

        // A stale authorization is renewed rather than failing the fulfilment.
        var stale = auth.Status is not ("CAPTURED" or "PARTIALLY_CAPTURED")
                    && auth.ExpiresAt is { } exp && exp <= DateTimeOffset.UtcNow;
        if (stale)
        {
            try
            {
                var renewed = await _paypal.ReauthorizeAsync(auth.Id, p.ReauthorizationCount + 1, p.Amount, p.Currency, ct);
                p.ReauthorizationCount++;
                p.AuthorizationStatus = renewed.Status;
                p.AuthorizationExpiresAt = renewed.ExpiresAt;
                await TouchAsync(p, ct);
                if (renewed.ExpiresAt is { } e2 && e2 <= DateTimeOffset.UtcNow)
                    throw ExpiredForOperator(orderId, auth, "PayPal returned an authorization that is still expired");
            }
            catch (PaymentException ex) when (ex.Code is not "outcome_unknown" && ex.StatusCode is >= 400 and < 500)
            {
                _logger.LogWarning(ex, "Reauthorization of {AuthId} for order {OrderId} refused", auth.Id, orderId);
                throw ExpiredForOperator(orderId, auth, ex.Message);
            }
        }

        CaptureInfo cap;
        try
        {
            cap = await _paypal.CaptureAsync(auth.Id, p.Amount, p.Currency, ct);
        }
        catch (PaymentException ex) when (ex.Code == "outcome_unknown")
        {
            throw;   // the capture request id is stable, so repeating the fulfil settles it without a second capture
        }

        if (cap.Status is "DECLINED" or "FAILED")
            throw new PaymentException(402, "capture_failed", $"PayPal reported the capture as {cap.Status}.");

        p.CaptureId = cap.Id;
        p.CaptureStatus = cap.Status;
        p.CapturedAmount = cap.Gross ?? cap.Amount ?? p.Amount;
        p.PayPalFee = cap.Fee;
        p.NetAmount = cap.Net;
        p.CapturedAt = DateTimeOffset.UtcNow;
        p.AuthorizationStatus = "CAPTURED";
        p.State = PaymentState.Fulfilled;
        await TouchAsync(p, ct);
        _logger.LogInformation("Order {OrderId} fulfilled: capture {CaptureId} {Status}", orderId, cap.Id, cap.Status);
        return ToView(order, p);
    }

    private static PaymentException ExpiredForOperator(int orderId, AuthorizationInfo auth, string detail) => new(409,
        "authorization_expired",
        $"The PayPal authorization {auth.Id} for order {orderId} expired on {auth.ExpiresAt:u} and could not be renewed ({detail}). " +
        "PayPal allows renewing an authorization only within its reauthorization window; after that the money is no longer held. " +
        "Cancel this order (POST /api/orders/{orderId}/cancel) and ask the shopper to place and pay for a new order.");

    // ------------------------------------------------------------------------------------------ cancel (void)

    public Task<OrderView> CancelAsync(int orderId, CancellationToken ct) =>
        _turns.Take($"order:{orderId}", () => CancelCore(orderId, ct), ct);

    private async Task<OrderView> CancelCore(int orderId, CancellationToken ct)
    {
        var (order, p) = await LoadAsync(orderId, null, ct);
        switch (p.State)
        {
            case PaymentState.Cancelled:
                return ToView(order, p);
            case PaymentState.Fulfilled or PaymentState.PartiallyRefunded or PaymentState.Refunded:
                throw PaymentException.Conflict("already_fulfilled",
                    "The order has been fulfilled and its money captured; use the refunds endpoint instead of cancelling.");
            case PaymentState.AwaitingPayment:
                p.State = PaymentState.Cancelled;
                await TouchAsync(p, ct);
                return ToView(order, p);
        }

        try
        {
            var voided = await _paypal.VoidAsync(p.AuthorizationId!, ct);
            p.AuthorizationStatus = voided.Status;
        }
        catch (PaymentException ex)
        {
            // Settle by reading: a voided authorization is the success regardless of how the write answered.
            AuthorizationInfo live;
            try { live = await _paypal.GetAuthorizationAsync(p.AuthorizationId!, ct); }
            catch (PaymentException) { throw ex; }
            if (live.Status != "VOIDED") throw;
            p.AuthorizationStatus = live.Status;
        }
        p.State = PaymentState.Cancelled;
        await TouchAsync(p, ct);
        _logger.LogInformation("Order {OrderId} cancelled; authorization {AuthId} released", orderId, p.AuthorizationId);
        return ToView(order, p);
    }

    // ------------------------------------------------------------------------------------------ refunds

    public Task<RefundOutcome> RefundAsync(int orderId, string buyer, string idempotencyKey, decimal? requested, CancellationToken ct) =>
        _turns.Take($"order:{orderId}", () => RefundCore(orderId, buyer, idempotencyKey, requested, ct), ct);

    private async Task<RefundOutcome> RefundCore(int orderId, string buyer, string key, decimal? requested, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length > 128)
            throw new PaymentException(400, "invalid_request", "An idempotency key of 1 to 128 characters is required.");
        if (requested is { } r0 && (r0 <= 0m || decimal.Round(r0, 2) != r0))
            throw new PaymentException(422, "invalid_amount", "The refund amount must be positive with at most two decimals.");

        var (order, p) = await LoadAsync(orderId, buyer, ct);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();

        var existing = p.Refunds.FirstOrDefault(x => x.IdempotencyKeyHash == hash);
        if (existing is not null)
        {
            if (requested is { } ra && ra != existing.Amount)
                throw PaymentException.Conflict("idempotency_key_reused", "This idempotency key was already used with a different amount.");
            try
            {
                var live = await _paypal.GetRefundAsync(existing.RefundId, ct);
                existing.Status = live.Status;
                await TouchAsync(p, ct);
            }
            catch (PaymentException ex) { _logger.LogWarning(ex, "Refund {RefundId} status refresh failed", existing.RefundId); }
            return new RefundOutcome(existing, ToView(order, p), true);
        }

        if (p.CaptureId is null || p.State is not (PaymentState.Fulfilled or PaymentState.PartiallyRefunded))
            throw PaymentException.Conflict("not_refundable", "Only a fulfilled (captured) order can be refunded.");

        var captured = p.CapturedAmount ?? p.Amount;
        var refunded = p.Refunds.Where(x => x.Status is not ("FAILED" or "CANCELLED")).Sum(x => x.Amount);
        var remaining = captured - refunded;
        var amount = requested ?? remaining;
        if (amount <= 0m)
            throw new PaymentException(422, "nothing_to_refund", "The captured payment has already been fully refunded.");
        if (amount > remaining)
            throw new PaymentException(422, "refund_exceeds_captured",
                $"Only {PayPalSettings.FormatAmount(remaining)} {p.Currency} of the {PayPalSettings.FormatAmount(captured)} captured remains refundable.");

        var info = await _paypal.RefundAsync(p.CaptureId, $"refund-{orderId}-{hash[..32]}", amount, p.Currency,
            orderId.ToString(), ct);
        if (info.Status is "FAILED" or "CANCELLED")
            throw new PaymentException(422, "refund_failed", $"PayPal reported the refund as {info.Status}.");

        var row = new PaymentRefund
        {
            OrderPaymentId = p.Id,
            IdempotencyKeyHash = hash,
            RefundId = info.Id,
            Status = info.Status,
            Amount = amount,
            Currency = p.Currency,
        };
        p.Refunds.Add(row);
        p.State = refunded + amount >= captured ? PaymentState.Refunded : PaymentState.PartiallyRefunded;
        await TouchAsync(p, ct);
        _logger.LogInformation("Order {OrderId} refund {RefundId} {Amount} {Currency} {Status}", orderId, info.Id, amount, p.Currency, info.Status);
        return new RefundOutcome(row, ToView(order, p), false);
    }

    // ------------------------------------------------------------------------------------------ reads

    public async Task<IReadOnlyList<OrderView>> MyOrdersAsync(string buyer, CancellationToken ct)
    {
        var orders = await _db.Orders.Include(o => o.OrderItems).Where(o => o.BuyerId == buyer)
            .OrderByDescending(o => o.Id).ToListAsync(ct);
        var ids = orders.Select(o => o.Id).ToList();
        var payments = await _db.OrderPayments.Include(x => x.Refunds).Where(x => ids.Contains(x.OrderId))
            .ToDictionaryAsync(x => x.OrderId, ct);
        return orders.Select(o => ToView(o, payments.TryGetValue(o.Id, out var pay) ? pay : NewPayment(o))).ToList();
    }

    // ------------------------------------------------------------------------------------------ reconciliation

    public const int WindowDays = 30;
    private const int MaxPagesPerWindow = 200;

    public async Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        from = new DateTimeOffset(from.UtcDateTime.Year, from.UtcDateTime.Month, from.UtcDateTime.Day, from.UtcDateTime.Hour,
            from.UtcDateTime.Minute, from.UtcDateTime.Second, TimeSpan.Zero);
        to = new DateTimeOffset(to.UtcDateTime.Year, to.UtcDateTime.Month, to.UtcDateTime.Day, to.UtcDateTime.Hour,
            to.UtcDateTime.Minute, to.UtcDateTime.Second, TimeSpan.Zero);
        if (to <= from)
            throw new PaymentException(400, "invalid_range", "'to' must be after 'from'.");
        if (to - from > TimeSpan.FromDays(3 * 365))
            throw new PaymentException(400, "invalid_range", "PayPal reports on at most the last three years; narrow the range.");

        // PayPal rejects an end date in the future: search up to now, and say so in the report.
        var searchTo = DateTimeOffset.UtcNow.AddSeconds(-1);
        searchTo = new DateTimeOffset(searchTo.Year, searchTo.Month, searchTo.Day, searchTo.Hour, searchTo.Minute, searchTo.Second, TimeSpan.Zero);
        if (searchTo > to) searchTo = to;
        if (searchTo <= from)
            throw new PaymentException(400, "invalid_range", "The range lies entirely in the future.");

        // PayPal answers at most 31 days per call: walk the range in windows, and every page of every window.
        var txns = new Dictionary<string, PayPalTransaction>();
        var windows = 0;
        var pages = 0;
        var complete = true;
        DateTimeOffset? lastRefreshed = null;
        for (var start = from; start < searchTo; start = start.AddDays(WindowDays))
        {
            var end = start.AddDays(WindowDays) < searchTo ? start.AddDays(WindowDays) : searchTo;
            windows++;
            var page = 1;
            while (true)
            {
                var result = await _paypal.SearchTransactionsAsync(start, end, page, ct);   // a failed page fails the whole report
                pages++;
                foreach (var t in result.Transactions) txns.TryAdd(t.TransactionId, t);
                if (result.LastRefreshed is { } lr && (lastRefreshed is null || lr < lastRefreshed)) lastRefreshed = lr;
                if (page >= result.TotalPages) break;
                if (page >= MaxPagesPerWindow) { complete = false; break; }
                page++;
            }
        }

        // eShop side
        var payments = await _db.OrderPayments.Include(x => x.Refunds)
            .Where(x => x.AuthorizationId != null || x.CaptureId != null).ToListAsync(ct);
        var known = new Dictionary<string, (OrderPayment Payment, string Kind, decimal? Amount)>(StringComparer.Ordinal);
        foreach (var p in payments)
        {
            if (p.AuthorizationId is not null) known[p.AuthorizationId] = (p, "authorization", p.Amount);
            if (p.CaptureId is not null) known[p.CaptureId] = (p, "capture", p.CapturedAmount);
            foreach (var r in p.Refunds) known[r.RefundId] = (p, "refund", r.Amount);
        }
        var byOrder = payments.ToDictionary(x => x.OrderId.ToString());

        var rows = new List<ReconciliationRow>();
        foreach (var t in txns.Values.OrderBy(t => t.Initiated))
        {
            (OrderPayment Payment, string Kind, decimal? Amount)? hit = null;
            string? via = null;
            if (known.TryGetValue(t.TransactionId, out var h1)) { hit = h1; via = "transaction_id"; }
            else if (t.ReferenceId is not null && known.TryGetValue(t.ReferenceId, out var h2)) { hit = h2; via = "paypal_reference_id"; }
            else if (!string.IsNullOrEmpty(t.CustomField) && byOrder.TryGetValue(t.CustomField, out var po))
            { hit = (po, "order", null); via = "custom_field"; }

            if (hit is null)
            {
                rows.Add(new ReconciliationRow(t.TransactionId, t.EventCode, t.Status, t.Amount, t.Currency, t.Initiated, null, null,
                    "paypal_only", "PayPal has this transaction; eShop has no payment referencing it."));
                continue;
            }

            var h = hit.Value;
            var amountDiffers = h.Amount is { } ea && t.Amount is { } pa && Math.Abs(ea) != Math.Abs(pa) && h.Kind != "authorization";
            rows.Add(new ReconciliationRow(t.TransactionId, t.EventCode, t.Status, t.Amount, t.Currency, t.Initiated,
                h.Payment.OrderId, h.Kind, amountDiffers ? "amount_mismatch" : via == "custom_field" ? "custom_field_only" : "matched",
                amountDiffers ? $"eShop recorded {h.Amount:0.00}, PayPal reports {t.Amount:0.00}." : via == "custom_field" ? "Only PayPal's custom field names this order number (not a PayPal id eShop stored); review, it may belong to another environment." : $"Matched on {via}."));
        }

        // eShop payments PayPal's report does not list (PayPal reporting lags; flag, don't assert)
        foreach (var p in payments)
        {
            var events = new List<(string Kind, string Id, DateTimeOffset? At, decimal? Amount)>();
            if (p.AuthorizationId is not null) events.Add(("authorization", p.AuthorizationId, p.AuthorizationCreatedAt, p.Amount));
            if (p.CaptureId is not null) events.Add(("capture", p.CaptureId, p.CapturedAt, p.CapturedAmount));
            foreach (var r in p.Refunds) events.Add(("refund", r.RefundId, r.CreatedAt, r.Amount));
            foreach (var ev in events)
            {
                if (ev.At is not { } at || at < from || at > searchTo) continue;
                // PayPal's report keys the captured sale by the capture id, and may reference the authorization from it
                if (txns.ContainsKey(ev.Id) || txns.Values.Any(t => t.ReferenceId == ev.Id)) continue;
                var delayed = lastRefreshed is null || at > lastRefreshed;
                rows.Add(new ReconciliationRow(ev.Id, null, null, ev.Amount, p.Currency, at, p.OrderId, ev.Kind,
                    delayed ? "eshop_only_pending_report" : "eshop_only",
                    delayed
                        ? "eShop recorded this after PayPal's report was last refreshed; it may simply not be reported yet."
                        : "eShop recorded this PayPal object but PayPal's report for the range does not list it."));
            }
        }

        return new ReconciliationReport(from, to, searchTo, windows, pages, complete, lastRefreshed, txns.Count, rows.OrderBy(r => r.When).ToList(),
            new ReconciliationSummary(
                rows.Count(r => r.Status == "matched"),
                rows.Count(r => r.Status == "paypal_only"),
                rows.Count(r => r.Status.StartsWith("eshop_only")),
                rows.Count(r => r.Status == "amount_mismatch"),
                rows.Count(r => r.Status == "custom_field_only")));
    }

    // ------------------------------------------------------------------------------------------ plumbing

    private async Task<(Order Order, OrderPayment Payment)> LoadAsync(int orderId, string? buyer, CancellationToken ct)
    {
        var order = await _db.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId, ct);
        if (order is null || (buyer is not null && order.BuyerId != buyer))
            throw PaymentException.NotFound("Order");   // never reveal another shopper's order

        var p = await _db.OrderPayments.Include(x => x.Refunds).FirstOrDefaultAsync(x => x.OrderId == orderId, ct);
        if (p is null)
        {
            // an order that predates the payment tables (e.g. placed by the storefront)
            p = NewPayment(order);
            _db.OrderPayments.Add(p);
            await _db.SaveChangesAsync(ct);
        }
        return (order, p);
    }

    private async Task TouchAsync(OrderPayment p, CancellationToken ct)
    {
        p.UpdatedAt = DateTimeOffset.UtcNow;
        // PayPal has already acted: this write must not be abandoned because the HTTP client hung up.
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    public static OrderView ToView(Order order, OrderPayment p) => new(
        order.Id, order.OrderDate, order.Total(), p.Currency,
        order.OrderItems.Select(i => new OrderLineView(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList(),
        new PaymentView(p.State, p.Amount, p.Currency, p.PayPalOrderId, p.AuthorizationId, p.AuthorizationStatus,
            p.AuthorizationExpiresAt, p.ReauthorizationCount, p.CaptureId, p.CaptureStatus, p.CapturedAmount, p.PayPalFee, p.NetAmount,
            p.PaymentMethodId, p.CardBrand, p.CardLastDigits,
            p.Refunds.Select(r => new RefundView(r.RefundId, r.Status, r.Amount, r.Currency, r.CreatedAt)).ToList(),
            p.Refunds.Where(r => r.Status is not ("FAILED" or "CANCELLED")).Sum(r => r.Amount)));
}

public sealed record OrderLineView(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);
public sealed record RefundView(string RefundId, string Status, decimal Amount, string Currency, DateTimeOffset CreatedAt);
public sealed record PaymentView(string State, decimal Amount, string Currency, string? PayPalOrderId, string? AuthorizationId,
    string? AuthorizationStatus, DateTimeOffset? AuthorizationExpiresAt, int ReauthorizationCount, string? CaptureId,
    string? CaptureStatus, decimal? CapturedAmount, decimal? PayPalFee, decimal? NetProceeds, string? PaymentMethodId,
    string? CardBrand, string? CardLastDigits, IReadOnlyList<RefundView> Refunds, decimal RefundedTotal);
public sealed record OrderView(int OrderId, DateTimeOffset OrderDate, decimal Total, string Currency,
    IReadOnlyList<OrderLineView> Items, PaymentView Payment);
public sealed record RefundOutcome(PaymentRefund Refund, OrderView Order, bool Replayed);

public sealed record ReconciliationRow(string PayPalId, string? EventCode, string? PayPalStatus, decimal? Amount, string? Currency,
    DateTimeOffset? When, int? OrderId, string? Kind, string Status, string Note);
public sealed record ReconciliationSummary(int Matched, int PayPalOnly, int EShopOnly, int AmountMismatch, int CustomFieldOnly);
public sealed record ReconciliationReport(DateTimeOffset From, DateTimeOffset To, DateTimeOffset SearchedTo, int Windows, int PagesFetched, bool Complete,
    DateTimeOffset? LastRefreshed, int PayPalTransactions, IReadOnlyList<ReconciliationRow> Rows, ReconciliationSummary Summary);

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
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Order placement, payment life cycle (authorize / capture / void / refund), saved cards and reconciliation.</summary>
public class PaymentService
{
    private static readonly TimeSpan HonorPeriod = TimeSpan.FromDays(3);
    private static readonly TimeSpan MaxReauthAge = TimeSpan.FromDays(29);
    private static readonly TimeSpan SearchWindow = TimeSpan.FromDays(30);   // PayPal allows at most 31 days per search
    private const int MaxWindows = 40;                                       // ~3.3 years; PayPal only keeps 3 years
    private const int MaxPagesPerWindow = 200;

    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly OrderLocks _locks;
    private readonly IUriComposer _uri;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(CatalogContext db, PayPalGateway paypal, OrderLocks locks, IUriComposer uri, ILogger<PaymentService> logger)
    {
        _db = db;
        _paypal = paypal;
        _locks = locks;
        _uri = uri;
        _logger = logger;
    }

    private string Currency => _paypal.Currency;

    // ================================================================ orders

    public async Task<OrderView> PlaceOrderAsync(string buyerId, PlaceOrderRequest request, CancellationToken ct)
    {
        if (request.Items is not { Count: > 0 })
            throw new PaymentException(400, "An order needs at least one item.", "NO_ITEMS");
        if (request.Items.Any(i => i.Quantity < 1 || i.Quantity > 1000))
            throw new PaymentException(400, "Each quantity must be between 1 and 1000.", "BAD_QUANTITY");

        var wanted = request.Items.GroupBy(i => i.CatalogItemId).ToDictionary(g => g.Key, g => g.Sum(i => i.Quantity));
        var ids = wanted.Keys.ToList();
        var catalog = await _db.CatalogItems.Where(c => ids.Contains(c.Id)).ToListAsync(ct);
        var missing = ids.Except(catalog.Select(c => c.Id)).ToList();
        if (missing.Count > 0)
            throw new PaymentException(404, $"Unknown catalog item id(s): {string.Join(", ", missing)}.", "UNKNOWN_ITEM");

        var items = catalog.Select(c => new OrderItem(
            new CatalogItemOrdered(c.Id, c.Name, _uri.ComposePicUri(c.PictureUri ?? "placeholder.png")), c.Price, wanted[c.Id])).ToList();

        var a = request.ShipToAddress;
        string Or(string? v, string d) => string.IsNullOrWhiteSpace(v) ? d : v.Trim();
        var address = new Address(Or(a?.Street, "Not provided"), Or(a?.City, "Not provided"), a?.State?.Trim() ?? "", Or(a?.Country, "Not provided"), Or(a?.ZipCode, "00000"));

        var order = new Order(buyerId, address, items);
        _db.Orders.Add(order);
        await _db.SaveChangesAsync(ct);

        var payment = await EnsurePaymentAsync(order, ct);
        return await ViewAsync(order, payment, ct);
    }

    public async Task<IReadOnlyList<OrderView>> MyOrdersAsync(string buyerId, CancellationToken ct)
    {
        var orders = await _db.Orders.Include(o => o.OrderItems).Where(o => o.BuyerId == buyerId).OrderByDescending(o => o.Id).ToListAsync(ct);
        var result = new List<OrderView>();
        foreach (var o in orders)
            result.Add(await ViewAsync(o, await EnsurePaymentAsync(o, ct), ct));
        return result;
    }

    // ================================================================ pay (authorize)

    public Task<OrderView> PayAsync(string buyerId, int orderId, PayOrderRequest request, CancellationToken ct) =>
        _locks.TakeTurn($"order-{orderId}", async () =>
        {
            var (order, payment) = await LoadAsync(orderId, buyerId, ct);

            // A second pay request (double click) is a repeat: the order already holds the authorization.
            if (payment.State is PaymentState.Authorized or PaymentState.Fulfilled)
                return await ViewAsync(order, payment, ct);
            if (payment.State == PaymentState.Cancelled)
                throw new PaymentException(409, "This order was cancelled.", "ORDER_CANCELLED");

            if ((request.Card is null) == (request.PaymentMethodId is null))
                throw new PaymentException(400, "Provide either card details or the id of one of your saved cards, not both.", "BAD_PAYMENT_SOURCE");

            CardInput? card = null;
            string? vaultId = null;
            if (request.PaymentMethodId is not null)
            {
                var saved = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.Id == request.PaymentMethodId && m.OwnerId == buyerId && m.DeletedAt == null, ct);
                if (saved is null)
                    throw new PaymentException(404, "Saved card not found.", "PAYMENT_METHOD_NOT_FOUND");
                vaultId = saved.PayPalTokenId;
                payment.SavedPaymentMethodId = saved.Id;
            }
            else
            {
                card = ValidateCard(request.Card!.Number, request.Card.Expiry, request.Card.SecurityCode, request.Card.Name);
            }

            // The hold must equal the order total to the cent.
            var total = Amounts.Round(order.Total(), Currency);
            if (total <= 0)
                throw new PaymentException(422, "The order total must be positive.", "BAD_TOTAL");
            payment.Amount = total;
            payment.Currency = Currency;

            AuthorizationInfo auth;
            try
            {
                auth = await _paypal.AuthorizeAsync(orderId, payment.RequestSalt, payment.AttemptNumber, total, card, vaultId, ct);
            }
            catch (PaymentException ex) when (ex.Definitive)
            {
                payment.AttemptNumber++;          // a refusal is final for that attempt; the next try is a new PayPal request
                await _db.SaveChangesAsync(CancellationToken.None);
                throw;
            }

            if (auth.Amount is { } held && held != total)
            {
                _logger.LogError("Order {OrderId}: PayPal held {Held} but the total is {Total}; voiding", orderId, held, total);
                try { await _paypal.VoidAsync(auth.AuthorizationId, $"void-mismatch-{payment.RequestSalt}-{payment.AttemptNumber}", ct); } catch (PaymentException) { }
                payment.AttemptNumber++;
                await _db.SaveChangesAsync(CancellationToken.None);
                throw new PaymentException(502, "PayPal held a different amount than the order total; the hold was released.", "AMOUNT_MISMATCH");
            }

            payment.State = PaymentState.Authorized;
            payment.PayPalOrderId = auth.PayPalOrderId;
            payment.AuthorizationId = auth.AuthorizationId;
            payment.AuthorizationStatus = auth.Status;
            payment.AuthorizedAmount = auth.Amount ?? total;
            payment.AuthorizedAt = auth.CreatedAt ?? DateTimeOffset.UtcNow;
            payment.AuthorizationExpiresAt = auth.ExpiresAt;
            await _db.SaveChangesAsync(CancellationToken.None);
            _logger.LogInformation("Order {OrderId} authorized: PayPal order {PayPalOrder}, authorization {Authorization}", orderId, auth.PayPalOrderId, auth.AuthorizationId);
            return await ViewAsync(order, payment, ct);
        }, ct);

    // ================================================================ fulfil (capture)

    public Task<OrderView> FulfilAsync(int orderId, CancellationToken ct) =>
        _locks.TakeTurn($"order-{orderId}", async () =>
        {
            var (order, payment) = await LoadAsync(orderId, null, ct);
            if (payment.State == PaymentState.Fulfilled)
                return await ViewAsync(order, payment, ct);   // already captured: that is the answer
            if (payment.State == PaymentState.Cancelled)
                throw new PaymentException(409, "The order was cancelled and cannot be fulfilled.", "ORDER_CANCELLED");
            if (payment.State != PaymentState.Authorized || payment.AuthorizationId is null)
                throw new PaymentException(409, "The order has no payment authorization yet; the shopper has to pay first.", "NOT_AUTHORIZED");

            var amount = payment.AuthorizedAmount ?? payment.Amount;
            CaptureInfo capture;
            try
            {
                capture = await _paypal.CaptureAsync(payment.AuthorizationId, amount, CaptureKey(payment), ct);
            }
            catch (PaymentException ex) when (ex.Definitive)
            {
                capture = await RenewAndCaptureAsync(order, payment, amount, ex, ct);
            }

            if (capture.Gross is { } gross && gross != amount)
            {
                _logger.LogError("Order {OrderId}: PayPal capture {Capture} reports {Gross} but {Amount} was requested", orderId, capture.CaptureId, gross, amount);
                throw new PaymentException(502, "PayPal reported a captured amount that differs from the authorized amount; the order was not marked fulfilled. Check capture " + capture.CaptureId + " in PayPal.", "CAPTURE_AMOUNT_MISMATCH", outcomeUnknown: true);
            }

            payment.State = PaymentState.Fulfilled;
            payment.CaptureId = capture.CaptureId;
            payment.CaptureStatus = capture.Status;
            payment.CapturedAmount = capture.Gross ?? amount;
            payment.PayPalFee = capture.Fee;
            payment.NetAmount = capture.Net;
            payment.CapturedAt = DateTimeOffset.UtcNow;
            payment.AuthorizationStatus = "CAPTURED";
            await _db.SaveChangesAsync(CancellationToken.None);
            _logger.LogInformation("Order {OrderId} fulfilled: capture {Capture} gross {Gross} fee {Fee} net {Net}", orderId, capture.CaptureId, capture.Gross, capture.Fee, capture.Net);
            return await ViewAsync(order, payment, ct);
        }, ct);

    private static string CaptureKey(OrderPayment p) => $"cap-{p.RequestSalt}-{p.ReauthorizationCount}";

    /// <summary>A refused capture on a stale authorization is renewed (reauthorized) and retried once; anything else stands.</summary>
    private async Task<CaptureInfo> RenewAndCaptureAsync(Order order, OrderPayment payment, decimal amount, PaymentException captureFailure, CancellationToken ct)
    {
        var auth = await _paypal.GetAuthorizationAsync(payment.AuthorizationId!, ct);
        var status = auth.Status?.Value;
        if (status is "VOIDED" or "DENIED")
            throw new PaymentException(409, $"The shopper's authorization is {status}; it can no longer be captured. Ask the shopper to pay again.", "AUTHORIZATION_" + status, definitive: true);

        var authorizedAt = payment.AuthorizedAt ?? DateTimeOffset.UtcNow;
        var expires = DateTimeOffset.TryParse(auth.ExpirationTime, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var e) ? e : payment.AuthorizationExpiresAt;
        var now = DateTimeOffset.UtcNow;
        var stale = now - authorizedAt >= HonorPeriod || (expires is not null && expires <= now);
        if (!stale)
            throw captureFailure;   // not a staleness problem: the refusal is the answer

        if (now - authorizedAt > MaxReauthAge || (expires is not null && expires <= now))
            throw new PaymentException(409,
                "The payment authorization has expired and can no longer be renewed (PayPal allows renewal only within 29 days). Cancel this order and ask the shopper to pay again, then fulfil.",
                "AUTHORIZATION_EXPIRED", definitive: true);

        AuthorizationInfo renewed;
        try
        {
            renewed = await _paypal.ReauthorizeAsync(payment.AuthorizationId!, amount, $"reauth-{payment.RequestSalt}-{payment.ReauthorizationCount + 1}", ct);
        }
        catch (PaymentException ex) when (ex.Definitive)
        {
            throw new PaymentException(409,
                $"The payment authorization is stale and PayPal refused to renew it ({ex.Message}). Cancel this order and ask the shopper to pay again, then fulfil.",
                "AUTHORIZATION_NOT_RENEWABLE", definitive: true, inner: ex);
        }

        payment.ReauthorizationCount++;
        payment.AuthorizationId = renewed.AuthorizationId;
        payment.AuthorizationStatus = renewed.Status;
        payment.AuthorizedAt = DateTimeOffset.UtcNow;
        payment.AuthorizationExpiresAt = renewed.ExpiresAt ?? payment.AuthorizationExpiresAt;
        await _db.SaveChangesAsync(CancellationToken.None);
        _logger.LogWarning("Order {OrderId}: stale authorization renewed (reauthorization #{Count})", payment.OrderId, payment.ReauthorizationCount);

        return await _paypal.CaptureAsync(payment.AuthorizationId, amount, CaptureKey(payment), ct);
    }

    // ================================================================ cancel (void)

    public Task<OrderView> CancelAsync(int orderId, CancellationToken ct) =>
        _locks.TakeTurn($"order-{orderId}", async () =>
        {
            var (order, payment) = await LoadAsync(orderId, null, ct);
            if (payment.State == PaymentState.Cancelled)
                return await ViewAsync(order, payment, ct);
            if (payment.State == PaymentState.Fulfilled)
                throw new PaymentException(409, "The order was already fulfilled and its payment captured; use a refund instead.", "ALREADY_FULFILLED");

            if (payment.State == PaymentState.Authorized && payment.AuthorizationId is not null)
            {
                try
                {
                    payment.VoidStatus = await _paypal.VoidAsync(payment.AuthorizationId, $"void-{payment.RequestSalt}", ct) ?? "VOIDED";
                }
                catch (PaymentException ex) when (ex.Definitive || ex.OutcomeUnknown)
                {
                    // The read that proves the hold is released: the authorization is VOIDED.
                    var auth = await _paypal.GetAuthorizationAsync(payment.AuthorizationId, ct);
                    if (auth.Status?.Value != "VOIDED")
                        throw;
                    payment.VoidStatus = "VOIDED";
                }
                payment.AuthorizationStatus = "VOIDED";
            }

            payment.State = PaymentState.Cancelled;
            payment.CancelledAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(CancellationToken.None);
            _logger.LogInformation("Order {OrderId} cancelled (void status {Void})", orderId, payment.VoidStatus);
            return await ViewAsync(order, payment, ct);
        }, ct);

    // ================================================================ refunds

    public Task<(OrderView Order, RefundView Refund)> RefundAsync(string buyerId, int orderId, RefundOrderRequest request, CancellationToken ct) =>
        _locks.TakeTurn($"order-{orderId}", async () =>
        {
            var key = request.IdempotencyKey?.Trim();
            if (string.IsNullOrEmpty(key) || key.Length > 200)
                throw new PaymentException(400, "A refund needs an idempotencyKey (1-200 characters).", "MISSING_IDEMPOTENCY_KEY");

            var (order, payment) = await LoadAsync(orderId, buyerId, ct);
            if (payment.State != PaymentState.Fulfilled || payment.CaptureId is null)
                throw new PaymentException(409, "Only a fulfilled (captured) order can be refunded.", "NOT_CAPTURED");

            var refunds = await _db.OrderRefunds.Where(r => r.OrderId == orderId).ToListAsync(ct);
            var existing = refunds.FirstOrDefault(r => r.CallerKey == key);
            decimal amount;
            OrderRefund row;
            if (existing is not null)
            {
                if (request.Amount is { } a && Amounts.Round(a, Currency) != existing.Amount)
                    throw new PaymentException(409, "This idempotency key was already used for a different refund amount.", "IDEMPOTENCY_KEY_REUSED");
                if (existing.PayPalRefundId is not null)
                    return (await ViewAsync(order, payment, ct), ToView(existing));   // the same key: the refund already exists
                row = existing;                 // an earlier attempt's outcome is unknown: resend under the same PayPal request id
                amount = existing.Amount;
            }
            else
            {
                var reserved = refunds.Where(r => r.Status is not ("FAILED" or "CANCELLED")).Sum(r => r.Amount);
                var remaining = (payment.CapturedAmount ?? 0m) - reserved;
                amount = request.Amount is { } req ? Amounts.Round(req, Currency) : remaining;
                if (amount <= 0)
                    throw new PaymentException(422, request.Amount is null ? "Nothing is left to refund." : "The refund amount must be positive.", "BAD_REFUND_AMOUNT");
                if (amount > remaining)
                    throw new PaymentException(422, $"Cannot refund {Amounts.Format(amount, Currency)} {Currency}: only {Amounts.Format(remaining, Currency)} of the captured payment is still refundable.", "REFUND_EXCEEDS_CAPTURE");
                row = new OrderRefund { OrderId = orderId, CallerKey = key, Amount = amount, PayPalRequestId = RefundRequestId(payment.RequestSalt, key) };
                _db.OrderRefunds.Add(row);
                await _db.SaveChangesAsync(ct);   // amount is reserved before PayPal is called; the unique index stops a racing duplicate
            }

            RefundInfo result;
            try
            {
                result = await _paypal.RefundAsync(payment.CaptureId, amount, row.PayPalRequestId, ct);
            }
            catch (PaymentException ex) when (ex.Definitive)
            {
                _db.OrderRefunds.Remove(row);      // PayPal refused: nothing was refunded, the reservation is released
                await _db.SaveChangesAsync(CancellationToken.None);
                throw;
            }

            if (result.Amount is { } refunded && refunded != amount)
                throw new PaymentException(502, $"PayPal reported a refund of {refunded} but {amount} was requested. Check refund {result.RefundId} in PayPal.", "REFUND_AMOUNT_MISMATCH", outcomeUnknown: true);

            row.PayPalRefundId = result.RefundId;
            row.Status = result.Status ?? "PENDING";
            await _db.SaveChangesAsync(CancellationToken.None);
            _logger.LogInformation("Order {OrderId} refund {Refund} of {Amount} ({Status})", orderId, row.PayPalRefundId, amount, row.Status);
            return (await ViewAsync(order, payment, ct), ToView(row));
        }, ct);

    private static string RefundRequestId(string salt, string key)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant()[..32];
        return $"ref-{salt}-{hash}";
    }

    // ================================================================ saved cards

    public async Task<PaymentMethodView> SaveCardAsync(string ownerId, SavePaymentMethodRequest request, CancellationToken ct)
    {
        var card = ValidateCard(request.Number, request.Expiry, request.SecurityCode, request.Name);
        var vaulted = await _paypal.SaveCardAsync(CustomerId(ownerId), card, ct);

        var existing = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.OwnerId == ownerId && m.PayPalTokenId == vaulted.TokenId && m.DeletedAt == null, ct);
        if (existing is not null)
            return ToView(existing);       // PayPal gave back the very same vaulted card

        var row = new SavedPaymentMethod
        {
            OwnerId = ownerId,
            PayPalTokenId = vaulted.TokenId,
            Brand = vaulted.Brand,
            Last4 = !string.IsNullOrEmpty(vaulted.Last4) && vaulted.Last4.Length >= 4 ? vaulted.Last4[^4..] : card.Number[^4..],
            Expiry = string.IsNullOrEmpty(vaulted.Expiry) ? card.Expiry : vaulted.Expiry,
        };
        _db.SavedPaymentMethods.Add(row);
        await _db.SaveChangesAsync(CancellationToken.None);
        _logger.LogInformation("Saved card {PaymentMethodId} ({Brand} ending {Last4})", row.Id, row.Brand, row.Last4);
        return ToView(row);
    }

    public async Task<IReadOnlyList<PaymentMethodView>> ListCardsAsync(string ownerId, CancellationToken ct) =>
        (await _db.SavedPaymentMethods.Where(m => m.OwnerId == ownerId && m.DeletedAt == null).OrderBy(m => m.CreatedAt).ToListAsync(ct)).Select(ToView).ToList();

    public async Task DeleteCardAsync(string ownerId, string paymentMethodId, CancellationToken ct)
    {
        var row = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.Id == paymentMethodId && m.OwnerId == ownerId && m.DeletedAt == null, ct);
        if (row is null)
            throw new PaymentException(404, "Saved card not found.", "PAYMENT_METHOD_NOT_FOUND");
        await _paypal.DeleteCardAsync(row.PayPalTokenId, ct);
        row.DeletedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    /// <summary>Opaque, stable per-shopper id sent to PayPal as merchant_customer_id (user names are not safe to send as-is).</summary>
    private static string CustomerId(string ownerId) =>
        "u" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("eshop:" + ownerId.ToLowerInvariant()))).ToLowerInvariant()[..24];

    private static PaymentMethodView ToView(SavedPaymentMethod m) =>
        new(m.Id, m.Brand, m.Last4, m.Expiry, $"{(string.IsNullOrEmpty(m.Brand) ? "Card" : m.Brand)} ending {m.Last4}, expires {m.Expiry}", m.CreatedAt);

    private static RefundView ToView(OrderRefund r) => new(r.PayPalRefundId, r.Status, r.Amount, r.CallerKey, r.CreatedAt);

    private static CardInput ValidateCard(string? number, string? expiry, string? cvc, string? name)
    {
        var digits = Regex.Replace(number ?? "", @"[\s-]", "");
        if (!Regex.IsMatch(digits, @"^\d{13,19}$"))
            throw new PaymentException(400, "The card number is not valid.", "BAD_CARD");
        if (!Regex.IsMatch(cvc ?? "", @"^\d{3,4}$"))
            throw new PaymentException(400, "The security code must be 3 or 4 digits.", "BAD_CARD");
        var m = Regex.Match(expiry?.Trim() ?? "", @"^(?:(?<y>\d{4})-(?<m>\d{2})|(?<m>\d{2})/(?<y>\d{4}|\d{2}))$");
        if (!m.Success)
            throw new PaymentException(400, "The expiry must look like 2030-12 or 12/30.", "BAD_CARD");
        var year = m.Groups["y"].Value.Length == 2 ? 2000 + int.Parse(m.Groups["y"].Value) : int.Parse(m.Groups["y"].Value);
        var month = int.Parse(m.Groups["m"].Value);
        if (month is < 1 or > 12)
            throw new PaymentException(400, "The expiry month is not valid.", "BAD_CARD");
        return new CardInput(digits, $"{year:D4}-{month:D2}", cvc!, string.IsNullOrWhiteSpace(name) ? null : name.Trim());
    }

    // ================================================================ reconciliation

    public async Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        from = from.ToUniversalTime();
        to = to.ToUniversalTime();
        if (from >= to)
            throw new PaymentException(400, "'from' must be earlier than 'to'.", "BAD_RANGE");

        var transactions = new Dictionary<string, PayPalServerSdk.Models.TransactionDetails>();
        var failed = new List<FailedWindow>();
        int windows = 0, pages = 0;
        var complete = true;
        string? note = null;

        for (var start = from; start < to; start += SearchWindow)
        {
            if (windows >= MaxWindows) { complete = false; note = $"Range truncated after {MaxWindows} windows; narrow the range."; break; }
            var end = start + SearchWindow < to ? start + SearchWindow : to;
            windows++;
            try
            {
                var page = 1;
                while (true)
                {
                    var r = await _paypal.SearchAsync(Fmt(start), Fmt(end), page, ct);
                    pages++;
                    foreach (var t in r.Items)
                    {
                        var id = t.TransactionInfo?.TransactionId;
                        if (id is not null) transactions[id] = t; else transactions[Guid.NewGuid().ToString()] = t;
                    }
                    if (page >= r.TotalPages) break;
                    if (++page > MaxPagesPerWindow) { complete = false; failed.Add(new FailedWindow(Fmt(start), Fmt(end), $"stopped after {MaxPagesPerWindow} pages")); break; }
                }
            }
            catch (PaymentException ex)
            {
                complete = false;
                failed.Add(new FailedWindow(Fmt(start), Fmt(end), ex.Message));
            }
        }

        // eShop side: every order with PayPal activity (or an authorization) inside the range.
        var payments = await _db.OrderPayments.Where(p => p.AuthorizationId != null).ToListAsync(ct);
        var refundRows = await _db.OrderRefunds.Where(r => r.PayPalRefundId != null).ToListAsync(ct);
        var idsByOrder = payments.ToDictionary(p => p.OrderId, p => new List<string?> { p.PayPalOrderId, p.AuthorizationId, p.CaptureId });
        foreach (var r in refundRows)
            if (idsByOrder.TryGetValue(r.OrderId, out var l)) l.Add(r.PayPalRefundId);
        var orderOfId = new Dictionary<string, int>();
        foreach (var (orderId, ids) in idsByOrder)
            foreach (var id in ids.Where(i => !string.IsNullOrEmpty(i)))
                orderOfId[id!] = orderId;

        var views = new List<ReconciledTransaction>();
        var matchedOrders = new HashSet<int>();
        foreach (var t in transactions.Values)
        {
            var i = t.TransactionInfo;
            int? orderId = null;
            if (i?.TransactionId is { } tid && orderOfId.TryGetValue(tid, out var o1)) orderId = o1;
            else if (i?.PaypalReferenceId is { } rid && orderOfId.TryGetValue(rid, out var o2)) orderId = o2;
            else if (int.TryParse(i?.CustomField, out var cf) && idsByOrder.ContainsKey(cf)) orderId = cf;
            if (orderId is { } m) matchedOrders.Add(m);
            views.Add(new ReconciledTransaction(i?.TransactionId, i?.PaypalReferenceId, i?.TransactionEventCode, i?.TransactionStatus,
                i?.TransactionAmount?.Value, i?.TransactionAmount?.CurrencyCode, i?.TransactionInitiationDate, i?.InvoiceId, i?.CustomField, orderId));
        }

        var inRange = payments.Where(p => p.AuthorizedAt is { } a && a >= from && a < to).ToList();
        var missing = inRange.Where(p => !matchedOrders.Contains(p.OrderId))
            .Select(p => new UnmatchedOrder(p.OrderId, p.State, "eShop has a PayPal authorization for this order but PayPal's transaction search has no matching record in the range (reporting can lag by up to 3 hours).",
                idsByOrder[p.OrderId].Where(x => !string.IsNullOrEmpty(x)).Select(x => x!).ToList()))
            .ToList();

        return new ReconciliationReport(Fmt(from), Fmt(to), complete, windows, pages, transactions.Count, views,
            views.Where(v => v.EshopOrderId is null).ToList(), missing, failed, note);
    }

    private static string Fmt(DateTimeOffset d) => d.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    // ================================================================ helpers

    private async Task<(Order Order, OrderPayment Payment)> LoadAsync(int orderId, string? buyerId, CancellationToken ct)
    {
        var order = await _db.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId, ct);
        // A shopper never learns another shopper's order exists.
        if (order is null || (buyerId is not null && order.BuyerId != buyerId))
            throw new PaymentException(404, "Order not found.", "ORDER_NOT_FOUND");
        return (order, await EnsurePaymentAsync(order, ct));
    }

    private async Task<OrderPayment> EnsurePaymentAsync(Order order, CancellationToken ct)
    {
        var payment = await _db.OrderPayments.FirstOrDefaultAsync(p => p.OrderId == order.Id, ct);
        if (payment is not null) return payment;
        payment = new OrderPayment { OrderId = order.Id, BuyerId = order.BuyerId, Currency = Currency, Amount = Amounts.Round(order.Total(), Currency) };
        _db.OrderPayments.Add(payment);
        try { await _db.SaveChangesAsync(ct); }
        catch (DbUpdateException)
        {
            _db.Entry(payment).State = EntityState.Detached;
            payment = await _db.OrderPayments.FirstAsync(p => p.OrderId == order.Id, ct);
        }
        return payment;
    }

    private async Task<OrderView> ViewAsync(Order order, OrderPayment p, CancellationToken ct)
    {
        var refunds = await _db.OrderRefunds.Where(r => r.OrderId == order.Id).OrderBy(r => r.Id).ToListAsync(ct);
        var counted = refunds.Where(r => r.Status is not ("FAILED" or "CANCELLED")).Sum(r => r.Amount);
        var refundable = p.State == PaymentState.Fulfilled ? Math.Max(0m, (p.CapturedAmount ?? 0m) - counted) : 0m;
        var payment = new PaymentView(p.State, p.Amount, p.Currency, p.SavedPaymentMethodId, p.AuthorizationId, p.AuthorizationStatus, p.AuthorizationExpiresAt,
            p.CaptureId, p.CaptureStatus, p.CapturedAmount, p.PayPalFee, p.NetAmount, counted, refundable, p.VoidStatus, refunds.Select(ToView).ToList());
        var items = order.OrderItems.Select(i => new OrderItemView(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList();
        return new OrderView(order.Id, order.BuyerId, order.OrderDate, Amounts.Round(order.Total(), Currency), Currency, items, payment);
    }
}

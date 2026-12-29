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
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record OrderLineInput(int CatalogItemId, int Quantity);
public record ShipToInput(string Street, string City, string? State, string Country, string ZipCode);
public record PayInput(string? SavedPaymentMethodId, CardInput? Card);

/// <summary>Application logic for orders, payments, refunds and saved cards. All PayPal access goes through <see cref="PayPalGateway"/>.</summary>
public class PaymentService
{
    private static readonly TimeSpan HonorPeriod = TimeSpan.FromDays(3);
    private static readonly TimeSpan ReauthWindow = TimeSpan.FromDays(29);
    private static readonly TimeSpan ReconciliationBudget = TimeSpan.FromSeconds(120);
    private const int MaxPagesPerWindow = 100;

    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly Turns _turns;
    private readonly IUriComposer _uriComposer;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(CatalogContext db, PayPalGateway paypal, Turns turns, IUriComposer uriComposer, ILogger<PaymentService> logger)
    {
        _db = db; _paypal = paypal; _turns = turns; _uriComposer = uriComposer; _logger = logger;
    }

    private static string Lock(int id) => $"order:{id}";
    private static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant()[..32];
    private static PaymentException Conflict(string code, string msg) => new(409, code, msg);

    // ------------------------------------------------------------------ orders

    public async Task<int> PlaceOrderAsync(string buyerId, IReadOnlyList<OrderLineInput>? lines, ShipToInput? shipTo, CancellationToken ct)
    {
        if (lines is null || lines.Count == 0) throw new PaymentException(400, "invalid_request", "At least one item is required.");
        if (lines.Any(l => l.Quantity <= 0)) throw new PaymentException(400, "invalid_request", "Quantities must be positive.");
        if (shipTo is null || string.IsNullOrWhiteSpace(shipTo.Street) || string.IsNullOrWhiteSpace(shipTo.City)
            || string.IsNullOrWhiteSpace(shipTo.Country) || string.IsNullOrWhiteSpace(shipTo.ZipCode))
            throw new PaymentException(400, "invalid_request", "A ship-to address (street, city, country, zipCode) is required.");

        var merged = lines.GroupBy(l => l.CatalogItemId).Select(g => new OrderLineInput(g.Key, g.Sum(x => x.Quantity))).ToList();
        var ids = merged.Select(l => l.CatalogItemId).ToList();
        var items = await _db.CatalogItems.Where(i => ids.Contains(i.Id)).ToDictionaryAsync(i => i.Id, ct);
        var missing = ids.Where(i => !items.ContainsKey(i)).ToList();
        if (missing.Count > 0) throw new PaymentException(400, "unknown_item", $"Unknown catalog item id(s): {string.Join(", ", missing)}.");

        var orderItems = merged.Select(l =>
        {
            var c = items[l.CatalogItemId];
            return new OrderItem(new CatalogItemOrdered(c.Id, c.Name, _uriComposer.ComposePicUri(c.PictureUri ?? "none")), c.Price, l.Quantity);
        }).ToList();
        var order = new Order(buyerId, new Address(shipTo.Street, shipTo.City, shipTo.State ?? "", shipTo.Country, shipTo.ZipCode), orderItems);
        var total = decimal.Round(order.Total(), 2, MidpointRounding.AwayFromZero);
        if (total <= 0) throw new PaymentException(400, "invalid_request", "The order total must be positive.");

        _db.Orders.Add(order);
        await _db.SaveChangesAsync(ct);
        _db.OrderPayments.Add(new OrderPayment { OrderId = order.Id, BuyerId = buyerId, Amount = total, Currency = _paypal.Currency });
        await _db.SaveChangesAsync(ct);
        return order.Id;
    }

    public async Task<IReadOnlyList<MyOrderView>> MyOrdersAsync(string buyerId, CancellationToken ct)
    {
        var orders = await _db.Orders.Include(o => o.OrderItems).Where(o => o.BuyerId == buyerId).OrderByDescending(o => o.Id).ToListAsync(ct);
        var ids = orders.Select(o => o.Id).ToList();
        var payments = await _db.OrderPayments.Where(p => ids.Contains(p.OrderId)).ToDictionaryAsync(p => p.OrderId, ct);
        var refunds = (await _db.PaymentRefunds.Where(r => ids.Contains(r.OrderId)).ToListAsync(ct)).ToLookup(r => r.OrderId);
        return orders.Where(o => payments.ContainsKey(o.Id)).Select(o => new MyOrderView(o.Id, o.OrderDate,
            o.OrderItems.Select(i => new OrderLineView(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList(),
            View(payments[o.Id], refunds[o.Id]))).ToList();
    }

    private async Task<OrderPayment> Load(int orderId, string? buyerId, CancellationToken ct)
    {
        var p = await _db.OrderPayments.FirstOrDefaultAsync(x => x.OrderId == orderId, ct);
        // Another shopper's order is indistinguishable from a missing one.
        if (p is null || (buyerId is not null && p.BuyerId != buyerId)) throw new PaymentException(404, "order_not_found", "Order not found.");
        // The tracked entity may be stale if another scope changed it while we waited for the turn.
        await _db.Entry(p).ReloadAsync(ct);
        return p;
    }

    private async Task<OrderPaymentView> ViewAsync(OrderPayment p, CancellationToken ct) =>
        View(p, await _db.PaymentRefunds.Where(r => r.OrderId == p.OrderId).ToListAsync(ct));

    private static OrderPaymentView View(OrderPayment p, IEnumerable<PaymentRefund> refunds) => new(
        p.OrderId, p.Status, p.Amount, p.Currency,
        p.AuthorizationId is null ? null : new AuthorizationView(p.AuthorizationId, p.AuthorizationStatus, p.AuthorizedAmount, p.AuthorizationExpiry),
        p.CaptureId is null ? null : new CaptureView(p.CaptureId, p.CaptureStatus, p.CapturedAmount, p.PayPalFee, p.NetAmount),
        p.RefundedAmount,
        refunds.Select(r => new RefundView(r.RefundId, r.Status, r.Amount)).ToList());

    // --------------------------------------------------------------------- pay

    public Task<OrderPaymentView> PayAsync(string buyerId, int orderId, PayInput input, CancellationToken ct) =>
        _turns.Take(Lock(orderId), async () =>
        {
            var p = await Load(orderId, buyerId, ct);
            if (p.Status != OrderPaymentStatus.AwaitingPayment)
            {
                // A double-click / retry on an order that already holds an authorization is a repeat: answer with it.
                if (p.AuthorizationId is not null && p.Status != OrderPaymentStatus.Cancelled) return await ViewAsync(p, ct);
                throw Conflict("order_not_payable", $"Order is {p.Status} and cannot be paid.");
            }

            if ((input.SavedPaymentMethodId is null) == (input.Card is null))
                throw new PaymentException(400, "invalid_request", "Provide either card details or savedPaymentMethodId.");
            string? vaultId = null;
            if (input.SavedPaymentMethodId is not null)
            {
                var m = await _db.SavedPaymentMethods.FirstOrDefaultAsync(x => x.PublicId == input.SavedPaymentMethodId && x.BuyerId == buyerId && x.DeletedAt == null, ct);
                if (m is null) throw new PaymentException(404, "payment_method_not_found", "Saved payment method not found.");
                vaultId = m.VaultId;
            }
            else if (string.IsNullOrWhiteSpace(input.Card!.Number) || string.IsNullOrWhiteSpace(input.Card.Expiry))
                throw new PaymentException(400, "invalid_request", "Card number and expiry are required.");

            if (p.PayPalOrderId is null)
            {
                p.PayPalOrderId = await _paypal.CreateAuthorizeOrderAsync(p.Amount, p.OrderId.ToString(), $"eshop-order-{p.OrderId}-{p.Attempt}", ct);
                await _db.SaveChangesAsync(ct);
            }

            AuthInfo? held = null;
            try
            {
                var result = await _paypal.AuthorizeAsync(p.PayPalOrderId, input.Card, vaultId, $"eshop-auth-{p.OrderId}-{p.Attempt}", ct);
                if (result.PayerActionRequired)
                {
                    await FailAttemptAsync(p, "shopper approval required", null);
                    throw new PaymentException(501, "shopper_approval_required", "PayPal requires the shopper to approve this card payment in a browser; that flow is not supported.");
                }
                held = result.Authorization;
            }
            catch (PaymentException ex) when (!ex.Definitive)
            {
                held = await RecoverAuthorizationAsync(p, ct);
                if (held is null) throw;
            }
            catch (PaymentException ex) when (ex.Code != "shopper_approval_required")
            {
                await FailAttemptAsync(p, ex.Message, ex.DebugId);
                throw;
            }

            if (held is null || held.Status is "DENIED" or "VOIDED")
            {
                await FailAttemptAsync(p, "authorization denied", null);
                throw new PaymentException(422, "authorization_denied", "The card was not authorized.");
            }
            if (held.Amount is { } amountHeld && amountHeld != p.Amount)
            {
                try { await _paypal.VoidAsync(held.Id, $"eshop-void-mismatch-{p.OrderId}-{p.Attempt}", ct); } catch (PaymentException) { }
                await FailAttemptAsync(p, "authorized amount mismatch", null);
                throw new PaymentException(502, "amount_mismatch", "PayPal authorized a different amount than the order total; the hold was released.");
            }

            p.AuthorizationId = held.Id;
            p.AuthorizationStatus = held.Status;
            p.AuthorizedAmount = held.Amount ?? p.Amount;
            p.AuthorizationCreated = held.Created ?? DateTimeOffset.UtcNow;
            p.AuthorizationExpiry = held.Expires;
            p.Status = OrderPaymentStatus.Authorized;
            p.AuthorizedAt = DateTimeOffset.UtcNow;
            p.LastError = null;
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Order {OrderId} authorized (PayPal order {PayPalOrderId}, authorization {AuthorizationId})", p.OrderId, p.PayPalOrderId, p.AuthorizationId);
            return await ViewAsync(p, ct);
        }, ct);

    private async Task FailAttemptAsync(OrderPayment p, string message, string? debugId)
    {
        p.Attempt++;
        p.PayPalOrderId = null;
        p.LastError = message.Length > 500 ? message[..500] : message;
        p.LastDebugId = debugId;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    /// <summary>After an ambiguous authorize: does PayPal already hold a live authorization for this total?</summary>
    private async Task<AuthInfo?> RecoverAuthorizationAsync(OrderPayment p, CancellationToken ct)
    {
        if (p.PayPalOrderId is null) return null;
        try
        {
            var pay = await _paypal.GetOrderPaymentsAsync(p.PayPalOrderId, ct);
            return pay?.Authorizations.FirstOrDefault(a => a.Amount == p.Amount && a.Status is not ("VOIDED" or "DENIED"));
        }
        catch (PaymentException) { return null; }
    }

    // ------------------------------------------------------------------ fulfil

    public Task<OrderPaymentView> FulfilAsync(int orderId, CancellationToken ct) =>
        _turns.Take(Lock(orderId), async () =>
        {
            var p = await Load(orderId, null, ct);
            if (p.CaptureId is not null) return await ViewAsync(p, ct); // already captured: repeat
            if (p.Status != OrderPaymentStatus.Authorized || p.AuthorizationId is null)
                throw Conflict("order_not_fulfillable", $"Order is {p.Status}; only an authorized order can be fulfilled.");

            var now = DateTimeOffset.UtcNow;
            var auth = await _paypal.GetAuthorizationAsync(p.AuthorizationId, ct);
            if (auth.Status is "CAPTURED" or "PARTIALLY_CAPTURED")
            {
                var cap = await RecoverCaptureAsync(p, ct);
                if (cap is not null) return await StoreCaptureAsync(p, cap, ct);
            }
            if (auth.Status is "VOIDED" or "DENIED")
                throw Conflict("authorization_unusable", $"The authorization is {auth.Status} and can no longer be captured. Cancel the order and ask the shopper to pay again.");
            if (auth.Expires is { } exp && now > exp)
                throw Conflict("authorization_expired", "The authorization has expired and can no longer be renewed. Cancel the order and ask the shopper to pay again.");

            var created = auth.Created ?? p.AuthorizationCreated ?? p.AuthorizedAt ?? now;
            if (now - created > HonorPeriod)
            {
                try
                {
                    var renewed = await _paypal.ReauthorizeAsync(p.AuthorizationId, p.Amount, $"eshop-reauth-{p.OrderId}-{Hash(p.AuthorizationId)}", ct);
                    p.AuthorizationCreated ??= created;
                    p.AuthorizationId = string.IsNullOrEmpty(renewed.Id) ? p.AuthorizationId : renewed.Id;
                    p.AuthorizationStatus = renewed.Status;
                    p.AuthorizationExpiry = renewed.Expires ?? p.AuthorizationExpiry;
                    await _db.SaveChangesAsync(ct);
                    _logger.LogWarning("Order {OrderId} authorization renewed before capture (now {AuthorizationId})", p.OrderId, p.AuthorizationId);
                }
                catch (PaymentException ex) when (ex.Definitive)
                {
                    _logger.LogWarning("Order {OrderId} reauthorization refused: {Message}", p.OrderId, ex.Message);
                    if (now - created > ReauthWindow)
                        throw Conflict("authorization_not_renewable", "The authorization is older than 29 days and cannot be renewed. Cancel the order and ask the shopper to pay again.");
                    // Still inside PayPal's validity window: try to capture the original authorization.
                }
            }

            CaptureInfo capture;
            try
            {
                capture = await _paypal.CaptureAsync(p.AuthorizationId, p.Amount, $"eshop-capture-{p.OrderId}-{Hash(p.AuthorizationId)}", ct);
            }
            catch (PaymentException ex) when (!ex.Definitive)
            {
                var found = await RecoverCaptureAsync(p, ct);
                if (found is null) throw;
                capture = found;
            }
            catch (PaymentException ex) when (ex.StatusCode is 409 or 422)
            {
                p.LastError = ex.Message; p.LastDebugId = ex.DebugId;
                await _db.SaveChangesAsync(CancellationToken.None);
                throw Conflict("capture_refused", $"PayPal could not capture this authorization ({ex.Message}) It may have expired or been voided: cancel the order and ask the shopper to pay again.");
            }
            return await StoreCaptureAsync(p, capture, ct);
        }, ct);

    private async Task<CaptureInfo?> RecoverCaptureAsync(OrderPayment p, CancellationToken ct)
    {
        if (p.PayPalOrderId is null) return null;
        try
        {
            var pay = await _paypal.GetOrderPaymentsAsync(p.PayPalOrderId, ct);
            return pay?.Captures.FirstOrDefault(c => c.Amount == p.Amount && (c.Status is "COMPLETED" or "PENDING"));
        }
        catch (PaymentException) { return null; }
    }

    private async Task<OrderPaymentView> StoreCaptureAsync(OrderPayment p, CaptureInfo capture, CancellationToken ct)
    {
        if (capture.Fee is null || capture.Net is null)
        {
            try { capture = await _paypal.GetCaptureAsync(capture.Id, ct); } catch (PaymentException) { }
        }
        p.CaptureId = capture.Id;
        p.CaptureStatus = capture.Status;
        p.CapturedAmount = capture.Amount ?? p.Amount;
        p.PayPalFee = capture.Fee;
        p.NetAmount = capture.Net;
        p.CapturedAt = DateTimeOffset.UtcNow;
        p.AuthorizationStatus = "CAPTURED";
        p.Status = OrderPaymentStatus.Fulfilled;
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Order {OrderId} fulfilled: capture {CaptureId} {Status}", p.OrderId, p.CaptureId, p.CaptureStatus);
        return await ViewAsync(p, ct);
    }

    // ------------------------------------------------------------------ cancel

    public Task<OrderPaymentView> CancelAsync(int orderId, CancellationToken ct) =>
        _turns.Take(Lock(orderId), async () =>
        {
            var p = await Load(orderId, null, ct);
            if (p.Status == OrderPaymentStatus.Cancelled) return await ViewAsync(p, ct);
            if (p.Status is OrderPaymentStatus.Fulfilled or OrderPaymentStatus.Refunded)
                throw Conflict("order_already_fulfilled", "The order is already fulfilled; refund it instead of cancelling.");

            if (p.AuthorizationId is not null && p.AuthorizationStatus != "VOIDED")
            {
                try
                {
                    await _paypal.VoidAsync(p.AuthorizationId, $"eshop-void-{p.OrderId}-{Hash(p.AuthorizationId)}", ct);
                }
                catch (PaymentException)
                {
                    var current = await _paypal.GetAuthorizationAsync(p.AuthorizationId, ct); // the read that proves the void
                    if (current.Status == "VOIDED") { }
                    else if (current.Status is "CAPTURED" or "PARTIALLY_CAPTURED") throw Conflict("order_already_captured", "The payment was already captured; refund it instead of cancelling.");
                    else throw;
                }
                p.AuthorizationStatus = "VOIDED";
            }
            p.Status = OrderPaymentStatus.Cancelled;
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Order {OrderId} cancelled; authorization released", p.OrderId);
            return await ViewAsync(p, ct);
        }, ct);

    // ----------------------------------------------------------------- refunds

    public Task<(RefundView Refund, OrderPaymentView Order)> RefundAsync(string buyerId, int orderId, decimal? amount, string? callerKey, CancellationToken ct) =>
        _turns.Take(Lock(orderId), async () =>
        {
            if (string.IsNullOrWhiteSpace(callerKey) || callerKey.Length > 128)
                throw new PaymentException(400, "invalid_request", "An idempotencyKey (1-128 chars) is required.");
            if (amount is { } a0 && (a0 <= 0 || decimal.Round(a0, 2) != a0))
                throw new PaymentException(400, "invalid_request", "The refund amount must be positive with at most two decimals.");

            var p = await Load(orderId, buyerId, ct);
            if (p.CaptureId is null || p.CapturedAmount is null)
                throw Conflict("order_not_captured", "Only a fulfilled (captured) order can be refunded.");

            var existing = await _db.PaymentRefunds.FirstOrDefaultAsync(r => r.OrderId == orderId && r.CallerKey == callerKey, ct);
            if (existing is not null && amount is { } ea && ea != existing.Amount)
                throw Conflict("idempotency_key_reused", "This idempotency key was already used for a different amount.");

            PaymentRefund refund;
            if (existing is null)
            {
                var reserved = await _db.PaymentRefunds.Where(r => r.OrderId == orderId).Select(r => r.Amount).ToListAsync(ct);
                var remaining = p.CapturedAmount.Value - reserved.Sum();
                var amt = amount ?? remaining;
                if (amt <= 0) throw Conflict("nothing_to_refund", "The captured amount has already been fully refunded.");
                if (amt > remaining) throw Conflict("refund_exceeds_captured", $"Only {PayPalGateway.Fmt(remaining)} {p.Currency} remains refundable.");
                refund = new PaymentRefund { OrderId = orderId, CallerKey = callerKey, CorrelationId = Guid.NewGuid().ToString("N"), Amount = amt, Currency = p.Currency };
                _db.PaymentRefunds.Add(refund);
                await _db.SaveChangesAsync(ct);
            }
            else
            {
                refund = existing;
                if (refund.RefundId is not null) return (new RefundView(refund.RefundId, refund.Status, refund.Amount), await ViewAsync(p, ct)); // repeat
            }

            try
            {
                var info = await _paypal.RefundAsync(p.CaptureId, refund.Amount, refund.CorrelationId, $"eshop-refund-{orderId}-{refund.CorrelationId}", ct);
                refund.RefundId = info.Id;
                refund.Status = info.Status;
                await _db.SaveChangesAsync(CancellationToken.None); // persist the PayPal id before anything else can fail
            }
            catch (PaymentException ex) when (ex.Definitive)
            {
                _db.PaymentRefunds.Remove(refund); // the refund did not happen: release the reservation
                await _db.SaveChangesAsync(CancellationToken.None);
                throw;
            }
            // non-definitive: the Pending row stays; the same key re-sends with the same PayPal request id.

            var done = await _db.PaymentRefunds.Where(r => r.OrderId == orderId && r.RefundId != null).Select(r => r.Amount).ToListAsync(ct);
            p.RefundedAmount = done.Sum();
            if (p.RefundedAmount >= p.CapturedAmount) p.Status = OrderPaymentStatus.Refunded;
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Order {OrderId} refunded {Amount}: refund {RefundId}", orderId, refund.Amount, refund.RefundId);
            return (new RefundView(refund.RefundId, refund.Status, refund.Amount), await ViewAsync(p, ct));
        }, ct);

    // ------------------------------------------------------------ saved cards

    public async Task<PaymentMethodView> SaveCardAsync(string buyerId, CardInput card, string? clientRequestId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(card.Number) || string.IsNullOrWhiteSpace(card.Expiry))
            throw new PaymentException(400, "invalid_request", "Card number and expiry are required.");
        var key = $"eshop-vault-{Hash(buyerId + "|" + (clientRequestId ?? Guid.NewGuid().ToString("N")))}";
        var token = await _paypal.CreatePaymentTokenAsync(card, Hash("buyer|" + buyerId), key, ct);
        if (token.PayerActionRequired)
        {
            try { await _paypal.DeletePaymentTokenAsync(token.VaultId, ct); } catch (PaymentException) { }
            throw new PaymentException(501, "shopper_approval_required", "PayPal requires the shopper to approve saving this card in a browser; that flow is not supported.");
        }
        var m = new SavedPaymentMethod
        {
            BuyerId = buyerId,
            VaultId = token.VaultId,
            Brand = token.Brand,
            Last4 = token.Last4 ?? Last4(card.Number),
            Expiry = token.Expiry ?? card.Expiry,
        };
        _db.SavedPaymentMethods.Add(m);
        await _db.SaveChangesAsync(ct);
        return ToView(m);
    }

    private static string Last4(string number)
    {
        var digits = new string(number.Where(char.IsDigit).ToArray());
        return digits.Length >= 4 ? digits[^4..] : "";
    }

    private static PaymentMethodView ToView(SavedPaymentMethod m) =>
        new(m.PublicId, m.Brand, m.Last4, m.Expiry, $"{m.Brand ?? "Card"} ending in {m.Last4} (exp {m.Expiry})");

    public async Task<IReadOnlyList<PaymentMethodView>> ListCardsAsync(string buyerId, CancellationToken ct) =>
        (await _db.SavedPaymentMethods.Where(m => m.BuyerId == buyerId && m.DeletedAt == null).OrderBy(m => m.Id).ToListAsync(ct)).Select(ToView).ToList();

    public Task<bool> DeleteCardAsync(string buyerId, string publicId, CancellationToken ct) =>
        _turns.Take("pm:" + publicId, async () =>
        {
            var m = await _db.SavedPaymentMethods.FirstOrDefaultAsync(x => x.PublicId == publicId && x.BuyerId == buyerId, ct);
            if (m is null || m.RemoteDeleted) throw new PaymentException(404, "payment_method_not_found", "Saved payment method not found.");
            // Unusable immediately; the PayPal token is removed right after (and re-tried if that call's outcome was unknown).
            m.DeletedAt ??= DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(ct);
            await _paypal.DeletePaymentTokenAsync(m.VaultId, ct);
            m.RemoteDeleted = true;
            await _db.SaveChangesAsync(ct);
            return true;
        }, ct);

    // ---------------------------------------------------------- reconciliation

    public async Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        if (to <= from) throw new PaymentException(400, "invalid_request", "'to' must be after 'from'.");
        if (to - from > TimeSpan.FromDays(365 * 3)) throw new PaymentException(400, "invalid_request", "The range may not exceed 3 years.");

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(ReconciliationBudget);
        var rows = new Dictionary<string, TransactionRow>();
        var complete = true;
        string? note = null;
        try
        {
            for (var start = from; start < to && complete; start = start.AddDays(30))
            {
                var end = start.AddDays(30) < to ? start.AddDays(30) : to;
                var page = 1; var total = 1;
                while (page <= total)
                {
                    if (page > MaxPagesPerWindow) { complete = false; note = $"Stopped at page {MaxPagesPerWindow} of the window starting {start:O}."; break; }
                    var r = await _paypal.SearchTransactionsAsync(start, end, page, budget.Token);
                    total = r.TotalPages;
                    foreach (var row in r.Rows) rows[$"{row.Id}|{row.EventCode}|{row.ReferenceId}"] = row;
                    page++;
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            complete = false; note = "The reconciliation time budget elapsed before the whole range was read.";
        }
        catch (PaymentException) when (!ct.IsCancellationRequested && budget.IsCancellationRequested)
        {
            complete = false; note = "The reconciliation time budget elapsed before the whole range was read.";
        }

        var payments = await _db.OrderPayments.Where(p => p.AuthorizationId != null || p.CaptureId != null).ToListAsync(ct);
        var refunds = await _db.PaymentRefunds.Where(r => r.RefundId != null).ToListAsync(ct);
        var local = new Dictionary<string, (int OrderId, string Kind, DateTimeOffset? At, decimal? Amount)>();
        foreach (var p in payments)
        {
            if (p.AuthorizationId is not null) local[p.AuthorizationId] = (p.OrderId, "authorization", p.AuthorizedAt, p.AuthorizedAmount);
            if (p.CaptureId is not null) local[p.CaptureId] = (p.OrderId, "capture", p.CapturedAt, p.CapturedAmount);
        }
        foreach (var r in refunds) local[r.RefundId!] = (r.OrderId, "refund", r.CreatedAt, r.Amount);

        var matched = new List<ReconciliationRow>(); var paypalOnly = new List<ReconciliationRow>();
        var seen = new HashSet<string>();
        foreach (var row in rows.Values)
        {
            var key = row.Id is not null && local.ContainsKey(row.Id) ? row.Id : row.ReferenceId is not null && local.ContainsKey(row.ReferenceId) ? row.ReferenceId : null;
            if (key is not null)
            {
                seen.Add(key);
                matched.Add(new ReconciliationRow(row.Id, row.ReferenceId, row.EventCode, row.Status, row.Amount, row.Currency, row.Date, local[key].OrderId, local[key].Kind));
            }
            else paypalOnly.Add(new ReconciliationRow(row.Id, row.ReferenceId, row.EventCode, row.Status, row.Amount, row.Currency, row.Date, null, null));
        }
        var eshopOnly = local.Where(kv => !seen.Contains(kv.Key) && kv.Value.At is { } at && at >= from && at <= to)
            .Select(kv => new ReconciliationRow(kv.Key, null, null, null, kv.Value.Amount, _paypal.Currency, kv.Value.At, kv.Value.OrderId, kv.Value.Kind)).ToList();
        if (eshopOnly.Count > 0 && note is null)
            note = "eshopOnly entries may simply not be in PayPal's reporting yet (its reporting can lag by up to 3 hours).";
        return new ReconciliationReport(from, to, complete, note, matched, paypalOnly, eshopOnly);
    }
}

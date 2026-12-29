using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record PlaceOrderItem(int CatalogItemId, int Quantity);
public record PlaceOrderCommand(IReadOnlyList<PlaceOrderItem>? Items, ShipTo? ShipToAddress);
public record ShipTo(string? Street, string? City, string? State, string? Country, string? ZipCode);
public record PayCommand(CardInput? Card, string? PaymentMethodId);
public record RefundCommand(string? IdempotencyKey, decimal? Amount);

/// <summary>Order placement and the money life cycle of an order: authorize, capture, void, refund.</summary>
public class OrderPaymentService
{
    private static readonly HashSet<string> DeadRefundStatuses = new(StringComparer.OrdinalIgnoreCase) { "FAILED", "CANCELLED" };

    private readonly CatalogContext _db;
    private readonly IPayPalGateway _paypal;
    private readonly Turns _turns;
    private readonly PayPalOptions _options;
    private readonly ILogger<OrderPaymentService> _logger;

    public OrderPaymentService(CatalogContext db, IPayPalGateway paypal, Turns turns, IOptions<PayPalOptions> options, ILogger<OrderPaymentService> logger)
    {
        _db = db;
        _paypal = paypal;
        _turns = turns;
        _options = options.Value;
        _logger = logger;
    }

    private string Currency => _options.CurrencyCode;
    private static string OrderKey(int orderId) => $"order:{orderId}";

    // ------------------------------------------------------------ placement

    public async Task<OrderView> PlaceOrderAsync(string userId, PlaceOrderCommand command, CancellationToken ct)
    {
        if (command.Items == null || command.Items.Count == 0)
            throw PaymentException.Invalid("An order needs at least one item.");
        if (command.Items.Any(i => i.Quantity < 1 || i.Quantity > 1000))
            throw PaymentException.Invalid("Item quantities must be between 1 and 1000.");

        var ids = command.Items.Select(i => i.CatalogItemId).Distinct().ToList();
        var catalog = await _db.CatalogItems.Where(c => ids.Contains(c.Id)).ToDictionaryAsync(c => c.Id, ct);
        var missing = ids.Where(id => !catalog.ContainsKey(id)).ToList();
        if (missing.Count > 0)
            throw PaymentException.Invalid($"Unknown catalog item id(s): {string.Join(", ", missing)}.");

        // Same item listed twice is one line with the summed quantity.
        var items = command.Items.GroupBy(i => i.CatalogItemId).Select(g =>
        {
            var c = catalog[g.Key];
            var ordered = new CatalogItemOrdered(c.Id, c.Name, string.IsNullOrEmpty(c.PictureUri) ? "none" : c.PictureUri);
            return new OrderItem(ordered, c.Price, g.Sum(x => x.Quantity));
        }).ToList();

        var ship = command.ShipToAddress;
        var address = new Address(
            Or(ship?.Street), Or(ship?.City), ship?.State ?? string.Empty, Or(ship?.Country), Or(ship?.ZipCode));
        var order = new Order(userId, address, items);
        if (order.Total() <= 0)
            throw PaymentException.Invalid("The order total must be greater than zero.");

        _db.Orders.Add(order);
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Order {OrderId} placed by {User}, total {Total} {Currency}", order.Id, userId, order.Total(), Currency);
        return ToView(order, null, []);
    }

    private static string Or(string? s) => string.IsNullOrWhiteSpace(s) ? "N/A" : s.Trim();

    // ---------------------------------------------------------------- reads

    public async Task<IReadOnlyList<OrderView>> MyOrdersAsync(string userId, CancellationToken ct)
    {
        var orders = await _db.Orders.Include(o => o.OrderItems).Where(o => o.BuyerId == userId)
            .OrderByDescending(o => o.Id).ToListAsync(ct);
        var ids = orders.Select(o => o.Id).ToList();
        var payments = await _db.OrderPayments.Where(p => ids.Contains(p.OrderId)).ToDictionaryAsync(p => p.OrderId, ct);
        var refunds = (await _db.OrderRefunds.Where(r => ids.Contains(r.OrderId)).ToListAsync(ct)).ToLookup(r => r.OrderId);
        return orders.Select(o => ToView(o, payments.GetValueOrDefault(o.Id), refunds[o.Id].ToList())).ToList();
    }

    public async Task<OrderView> GetOrderAsync(int orderId, string? ownerUserId, CancellationToken ct) =>
        await ViewAsync(await LoadOrderAsync(orderId, ownerUserId, ct), ct);

    // ------------------------------------------------------------------ pay

    public Task<OrderView> PayAsync(int orderId, string userId, PayCommand command, CancellationToken ct) =>
        _turns.TakeAsync(OrderKey(orderId), async () =>
        {
            var order = await LoadOrderAsync(orderId, userId, ct);

            // A repeat (double-click, retry): the order already holds / took the money -> that is the answer.
            if (order.Status is OrderStatus.Authorized or OrderStatus.Fulfilled)
                return await ViewAsync(order, ct);
            if (order.Status == OrderStatus.Cancelled)
                throw PaymentException.Conflict("The order was cancelled and cannot be paid.");

            var hasSaved = !string.IsNullOrWhiteSpace(command.PaymentMethodId);
            if (hasSaved == (command.Card != null))
                throw PaymentException.Invalid("Provide either card details or a paymentMethodId, not both and not neither.");

            string? vaultId = null, paidWith = null;
            if (hasSaved)
            {
                // Ownership gate: only a card this shopper saved (and has not deleted) can pay.
                var saved = await _db.SavedPaymentMethods
                    .FirstOrDefaultAsync(m => m.UserId == userId && m.VaultId == command.PaymentMethodId, ct)
                    ?? throw PaymentException.NotFound("Payment method");
                vaultId = saved.VaultId;
                paidWith = $"{saved.Brand} ending {saved.LastDigits}";
            }
            else
            {
                CardValidator.Validate(command.Card!);
            }

            var total = order.Total();
            var payment = await _db.OrderPayments.FirstOrDefaultAsync(p => p.OrderId == orderId, ct);
            if (payment == null)
            {
                payment = new OrderPayment { OrderId = orderId, Reference = $"eshop-{orderId}-{Guid.NewGuid():N}", Currency = Currency, Amount = total };
                _db.OrderPayments.Add(payment);
                await _db.SaveChangesAsync(ct);
            }

            AuthorizationInfo? auth = null;
            string? payPalOrderId = payment.PayPalOrderId;

            // A previous attempt got as far as a PayPal order but we never saw the outcome: read before writing.
            if (payPalOrderId != null)
            {
                var existing = await _paypal.GetOrderAsync(payPalOrderId, ct);
                auth = existing.Authorization;
            }

            try
            {
                if (auth == null)
                {
                    GatewayOrderResult result;
                    if (payPalOrderId == null)
                    {
                        result = await _paypal.CreateAuthorizedOrderAsync($"{payment.Reference}-pay-{payment.Attempt}", payment.Reference,
                            total, payment.Currency, command.Card, vaultId, ct);
                        payment.PayPalOrderId = payPalOrderId = result.OrderId;
                        await _db.SaveChangesAsync(ct);
                    }
                    else
                    {
                        result = new GatewayOrderResult(payPalOrderId, null, null, false);
                    }

                    if (result.PayerActionRequired)
                        throw new PaymentException(422, "PayPal requires the shopper to approve this payment in a browser; that is not supported.", "payer_action_required");

                    if (result.Authorization == null)
                        result = await _paypal.AuthorizeOrderAsync($"{payment.Reference}-auth-{payment.Attempt}", payPalOrderId!, command.Card, vaultId, ct);
                    if (result.PayerActionRequired)
                        throw new PaymentException(422, "PayPal requires the shopper to approve this payment in a browser; that is not supported.", "payer_action_required");
                    auth = result.Authorization;
                }
            }
            catch (PayPalException ex) when (!ex.OutcomeUnknown && ex.ProviderStatus is >= 400 and < 500)
            {
                await AbandonAttemptAsync(payment, ct);
                throw new PaymentException(402, ex.Message, ex.Code, ex);
            }
            catch (PaymentException ex) when (ex.Code == "payer_action_required")
            {
                await AbandonAttemptAsync(payment, ct);
                throw;
            }

            if (auth == null || string.Equals(auth.Status, "DENIED", StringComparison.OrdinalIgnoreCase))
            {
                await AbandonAttemptAsync(payment, ct);
                throw new PaymentException(402, "The card was declined; no money was held.", "declined");
            }

            if (auth.Amount != null && auth.Amount.Value != total)
            {
                // Must equal the order total to the cent: never keep a hold of any other size.
                _logger.LogError("Order {OrderId}: PayPal held {Held} but the total is {Total}; voiding", orderId, auth.Amount, total);
                await _paypal.VoidAsync($"{payment.Reference}-void-{auth.Id}", auth.Id, ct);
                await AbandonAttemptAsync(payment, ct);
                throw new PaymentException(502, "The held amount did not match the order total; the hold was released.", "amount_mismatch");
            }

            payment.AuthorizationId = auth.Id;
            payment.AuthorizationStatus = auth.Status;
            payment.AuthorizedAmount = auth.Amount ?? total;
            payment.AuthorizedAt = auth.CreatedAt ?? DateTimeOffset.UtcNow;
            payment.AuthorizationExpiresAt = auth.ExpiresAt;
            payment.PaidWith = paidWith;
            order.MarkAuthorized();
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Order {OrderId} authorized: authorization {AuthorizationId} {Amount} {Currency}", orderId, auth.Id, total, payment.Currency);
            return await ViewAsync(order, ct);
        }, ct);

    private async Task AbandonAttemptAsync(OrderPayment payment, CancellationToken ct)
    {
        // Definitive refusal: the next try is a fresh attempt with fresh PayPal request ids.
        payment.Attempt++;
        payment.PayPalOrderId = null;
        await _db.SaveChangesAsync(ct);
    }

    // --------------------------------------------------------------- fulfil

    public Task<OrderView> FulfilAsync(int orderId, CancellationToken ct) =>
        _turns.TakeAsync(OrderKey(orderId), async () =>
        {
            var order = await LoadOrderAsync(orderId, null, ct);
            var payment = await _db.OrderPayments.FirstOrDefaultAsync(p => p.OrderId == orderId, ct);

            if (order.Status == OrderStatus.Fulfilled && payment?.CaptureId != null)
                return await ViewAsync(order, ct);   // repeat: already captured
            if (order.Status != OrderStatus.Authorized || payment?.AuthorizationId == null)
                throw PaymentException.Conflict($"Only an order with a payment hold can be fulfilled (status is {order.Status}).");

            var total = order.Total();
            var now = DateTimeOffset.UtcNow;
            var current = await _paypal.GetAuthorizationAsync(payment.AuthorizationId, ct);
            payment.AuthorizationStatus = current.Status;
            payment.AuthorizationExpiresAt = current.ExpiresAt;

            if (IsStatus(current, "VOIDED") || IsStatus(current, "DENIED"))
                throw PaymentException.Conflict($"The payment hold is {current.Status}. It cannot be captured: cancel this order and ask the shopper to pay again.", "authorization_unusable");

            var stale = current.ExpiresAt != null && now >= current.ExpiresAt;
            if (stale)
                await ReauthorizeAsync(order, payment, total, ct);

            CaptureInfo capture;
            try
            {
                capture = await CaptureAsync(payment, orderId, total, ct);
            }
            catch (PayPalException ex) when (!stale && ex.Issues.Any(i => i.Contains("EXPIRED", StringComparison.OrdinalIgnoreCase)))
            {
                // PayPal says the hold is stale although its expiry time had not passed: renew once, then capture.
                await ReauthorizeAsync(order, payment, total, ct);
                capture = await CaptureAsync(payment, orderId, total, ct);
            }

            if (IsDeadCapture(capture.Status))
                throw PaymentException.Conflict($"PayPal did not complete the capture (status {capture.Status}); the order stays unfulfilled.", "capture_failed");

            payment.CaptureId = capture.Id;
            payment.CaptureStatus = capture.Status;
            payment.CapturedAmount = capture.Gross ?? total;
            payment.PayPalFee = capture.Fee;
            payment.NetAmount = capture.Net;
            payment.CapturedAt = now;
            payment.AuthorizationStatus = "CAPTURED";
            order.MarkFulfilled();
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Order {OrderId} fulfilled: capture {CaptureId} gross {Gross} fee {Fee} net {Net}", orderId, capture.Id, payment.CapturedAmount, capture.Fee, capture.Net);
            return await ViewAsync(order, ct);
        }, ct);

    private static bool IsStatus(AuthorizationInfo a, string s) => string.Equals(a.Status, s, StringComparison.OrdinalIgnoreCase);
    private static bool IsDeadCapture(string? s) => s != null && (s.Equals("DECLINED", StringComparison.OrdinalIgnoreCase) || s.Equals("FAILED", StringComparison.OrdinalIgnoreCase));

    private Task<CaptureInfo> CaptureAsync(OrderPayment payment, int orderId, decimal total, CancellationToken ct) =>
        // Deterministic per (order, hold): a repeated or recovered capture returns the same capture, never a second one.
        _paypal.CaptureAsync($"{payment.Reference}-cap-{payment.Reauthorizations}", payment.AuthorizationId!, total, payment.Currency, payment.Reference, ct);

    private async Task ReauthorizeAsync(Order order, OrderPayment payment, decimal total, CancellationToken ct)
    {
        var n = payment.Reauthorizations + 1;
        try
        {
            var renewed = await _paypal.ReauthorizeAsync($"{payment.Reference}-reauth-{n}", payment.AuthorizationId!, total, payment.Currency, ct);
            payment.Reauthorizations = n;
            payment.AuthorizationId = renewed.Id;
            payment.AuthorizationStatus = renewed.Status;
            payment.AuthorizationExpiresAt = renewed.ExpiresAt;
            payment.AuthorizedAt = renewed.CreatedAt ?? DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Order {OrderId}: authorization renewed as {AuthorizationId}", order.Id, renewed.Id);
        }
        catch (PayPalException ex) when (!ex.OutcomeUnknown && ex.ProviderStatus is >= 400 and < 500)
        {
            var since = payment.AuthorizedAt?.ToString("u") ?? "an earlier date";
            throw PaymentException.Conflict(
                $"The payment hold placed {since} has gone stale and PayPal refused to renew it ({ex.Code}{(ex.Issues.Count > 0 ? ": " + string.Join(", ", ex.Issues) : "")}). " +
                "Holds can be renewed only between day 4 and day 29 after they were placed. Cancel this order (POST /api/orders/" + order.Id + "/cancel) and ask the shopper to place and pay a new order.",
                "authorization_expired");
        }
    }

    // --------------------------------------------------------------- cancel

    public Task<OrderView> CancelAsync(int orderId, CancellationToken ct) =>
        _turns.TakeAsync(OrderKey(orderId), async () =>
        {
            var order = await LoadOrderAsync(orderId, null, ct);
            if (order.Status == OrderStatus.Cancelled) return await ViewAsync(order, ct);
            if (order.Status == OrderStatus.Fulfilled)
                throw PaymentException.Conflict("The order is already fulfilled; use a refund instead of cancelling.");

            var payment = await _db.OrderPayments.FirstOrDefaultAsync(p => p.OrderId == orderId, ct);
            if (order.Status == OrderStatus.Authorized && payment?.AuthorizationId != null)
            {
                var current = await _paypal.GetAuthorizationAsync(payment.AuthorizationId, ct);
                if (IsStatus(current, "CAPTURED") || IsStatus(current, "PARTIALLY_CAPTURED"))
                    throw PaymentException.Conflict("PayPal reports the hold was already captured; this order cannot be cancelled.");
                if (!IsStatus(current, "VOIDED"))
                    await _paypal.VoidAsync($"{payment.Reference}-void-{payment.Reauthorizations}", payment.AuthorizationId, ct);
                payment.AuthorizationStatus = "VOIDED";
                payment.VoidedAt = DateTimeOffset.UtcNow;
            }
            order.MarkCancelled();
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Order {OrderId} cancelled", orderId);
            return await ViewAsync(order, ct);
        }, ct);

    // --------------------------------------------------------------- refund

    public Task<RefundResultView> RefundAsync(int orderId, string userId, RefundCommand command, CancellationToken ct)
    {
        var key = command.IdempotencyKey?.Trim();
        if (string.IsNullOrEmpty(key) || key.Length > 128)
            throw PaymentException.Invalid("An idempotency key (1-128 characters) is required.");
        if (command.Amount is <= 0 || command.Amount != null && decimal.Round(command.Amount.Value, 2) != command.Amount)
            throw PaymentException.Invalid("The refund amount must be positive with at most two decimals.");

        return _turns.TakeAsync(OrderKey(orderId), async () =>
        {
            var order = await LoadOrderAsync(orderId, userId, ct);
            var payment = await _db.OrderPayments.FirstOrDefaultAsync(p => p.OrderId == orderId, ct);
            if (order.Status != OrderStatus.Fulfilled || payment?.CaptureId == null || payment.CapturedAmount == null)
                throw PaymentException.Conflict("Only a fulfilled (captured) order can be refunded.");

            var refunds = await _db.OrderRefunds.Where(r => r.OrderId == orderId).ToListAsync(ct);
            var refund = refunds.FirstOrDefault(r => r.IdempotencyKey == key);
            var replayed = refund != null;

            if (refund != null)
            {
                if (command.Amount != null && command.Amount != refund.Amount)
                    throw PaymentException.Conflict("This idempotency key was already used for a refund of a different amount.", "idempotency_key_reuse");
            }
            else
            {
                var remaining = payment.CapturedAmount.Value - refunds.Where(Counts).Sum(r => r.Amount);
                if (remaining <= 0)
                    throw PaymentException.Conflict("The captured payment is already fully refunded.", "fully_refunded");
                var amount = command.Amount ?? remaining;
                if (amount > remaining)
                    throw new PaymentException(422, $"The refund ({amount:0.00}) exceeds what is still refundable ({remaining:0.00}).", "exceeds_refundable");

                refund = new OrderRefund { OrderId = orderId, IdempotencyKey = key, Amount = amount, Currency = payment.Currency };
                _db.OrderRefunds.Add(refund);   // reserves the amount before PayPal is called
                try { await _db.SaveChangesAsync(ct); }
                catch (DbUpdateException) { throw PaymentException.Conflict("A refund with this idempotency key is already being processed.", "in_progress"); }
                refunds.Add(refund);
            }

            if (refund.RefundId == null)
            {
                try
                {
                    var info = await _paypal.RefundAsync($"{payment.Reference}-refund-{Hash(key)}", payment.CaptureId, refund.Amount, refund.Currency, ct);
                    refund.RefundId = info.Id;
                    refund.Status = info.Status ?? "PENDING";
                    await _db.SaveChangesAsync(ct);
                }
                catch (PayPalException ex) when (!ex.OutcomeUnknown)
                {
                    // PayPal refused: nothing moved, release the reserved amount (the key can be used again).
                    _db.OrderRefunds.Remove(refund);
                    await _db.SaveChangesAsync(ct);
                    throw;
                }
            }
            else if (string.Equals(refund.Status, "PENDING", StringComparison.OrdinalIgnoreCase))
            {
                var live = await _paypal.GetRefundAsync(refund.RefundId, ct);
                refund.Status = live.Status ?? refund.Status;
                await _db.SaveChangesAsync(ct);
            }

            var refunded = refunds.Where(Counts).Sum(r => r.Amount);
            return new RefundResultView(refund.RefundId, orderId, refund.Status, refund.Amount, refunded, payment.CapturedAmount.Value - refunded, replayed);
        }, ct);
    }

    private static bool Counts(OrderRefund r) => !DeadRefundStatuses.Contains(r.Status);

    private static string Hash(string key) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant()[..40];

    // -------------------------------------------------------------- helpers

    private async Task<Order> LoadOrderAsync(int orderId, string? ownerUserId, CancellationToken ct)
    {
        var order = await _db.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId, ct);
        // Somebody else's order is indistinguishable from a missing one.
        if (order == null || (ownerUserId != null && order.BuyerId != ownerUserId))
            throw PaymentException.NotFound("Order");
        return order;
    }

    private async Task<OrderView> ViewAsync(Order order, CancellationToken ct)
    {
        var payment = await _db.OrderPayments.FirstOrDefaultAsync(p => p.OrderId == order.Id, ct);
        var refunds = await _db.OrderRefunds.Where(r => r.OrderId == order.Id).ToListAsync(ct);
        return ToView(order, payment, refunds);
    }

    private OrderView ToView(Order order, OrderPayment? payment, List<OrderRefund> refunds)
    {
        PaymentView? view = null;
        if (payment != null)
        {
            var refunded = refunds.Where(Counts).Sum(r => r.Amount);
            var refundable = payment.CapturedAmount == null ? 0m : payment.CapturedAmount.Value - refunded;
            var state = payment.CaptureId != null
                ? (refunded <= 0 ? "Captured" : refundable <= 0 ? "Refunded" : "PartiallyRefunded")
                : payment.VoidedAt != null ? "Voided"
                : payment.AuthorizationId != null ? "Authorized" : "NotAuthorized";
            view = new PaymentView(state, payment.PayPalOrderId, payment.AuthorizationId, payment.AuthorizationStatus, payment.AuthorizedAmount,
                payment.AuthorizationExpiresAt, payment.CaptureId, payment.CaptureStatus, payment.CapturedAmount, payment.PayPalFee, payment.NetAmount,
                refunded, refundable, payment.PaidWith,
                refunds.OrderBy(r => r.Id).Select(r => new RefundView(r.RefundId, r.IdempotencyKey, r.Amount, r.Status, r.CreatedAt)).ToList());
        }
        return new OrderView(order.Id, order.Status.ToString(), order.Total(), payment?.Currency ?? Currency, order.OrderDate,
            order.OrderItems.Select(i => new OrderItemView(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList(), view);
    }
}

public static class CardValidator
{
    public static void Validate(CardInput card)
    {
        var digits = new string((card.Number ?? string.Empty).Where(char.IsDigit).ToArray());
        if (digits.Length is < 12 or > 19) throw PaymentException.Invalid("A valid card number is required.");
        card.Number = digits;
        card.Expiry = CardExpiry.Normalize(card.Expiry);
        if (card.Expiry == null || !System.Text.RegularExpressions.Regex.IsMatch(card.Expiry, @"^\d{4}-(0[1-9]|1[0-2])$"))
            throw PaymentException.Invalid("A valid expiry (YYYY-MM) is required.");
        if (string.IsNullOrWhiteSpace(card.SecurityCode)) throw PaymentException.Invalid("The card security code is required.");
        if (string.IsNullOrWhiteSpace(card.Name)) throw PaymentException.Invalid("The cardholder name is required.");
    }
}

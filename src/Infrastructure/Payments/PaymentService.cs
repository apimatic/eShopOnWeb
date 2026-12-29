using Order = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Order;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using PayPalServerSdk.Models;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class PaymentService : IPaymentService
{
    private static readonly TimeSpan HonorPeriod = TimeSpan.FromDays(3);
    private static readonly TimeSpan MaxReauthAge = TimeSpan.FromDays(29);
    private static readonly HashSet<string> ZeroDecimalCurrencies = new(StringComparer.OrdinalIgnoreCase) { "JPY", "HUF", "TWD" };

    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly PayPalSettings _settings;
    private readonly ISavedCardService _cards;
    private readonly KeyedLocks _locks;
    private readonly TimeProvider _clock;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(CatalogContext db, PayPalGateway paypal, PayPalSettings settings, ISavedCardService cards, KeyedLocks locks,
        ILogger<PaymentService> logger, TimeProvider? clock = null)
    {
        _db = db;
        _paypal = paypal;
        _settings = settings;
        _cards = cards;
        _locks = locks;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    private string Currency => _settings.Currency!.Trim().ToUpperInvariant();
    private int Digits => ZeroDecimalCurrencies.Contains(Currency) ? 0 : 2;
    private decimal Round(decimal d) => Math.Round(d, Digits, MidpointRounding.AwayFromZero);
    private string Fmt(decimal d) => Round(d).ToString("F" + Digits, CultureInfo.InvariantCulture);

    // ------------------------------------------------------------------ orders

    public async Task<int> PlaceOrderAsync(string buyerId, IReadOnlyList<OrderLineInput> items, CancellationToken ct)
    {
        if (items is null || items.Count == 0) throw PaymentException.BadRequest("An order needs at least one item.");
        if (items.Any(i => i.Quantity < 1 || i.Quantity > 10_000))
            throw PaymentException.BadRequest("Quantities must be between 1 and 10000.");

        var wanted = items.GroupBy(i => i.CatalogItemId).ToDictionary(g => g.Key, g => g.Sum(i => i.Quantity));
        var catalog = await _db.CatalogItems.Where(c => wanted.Keys.Contains(c.Id)).ToListAsync(ct);
        var missing = wanted.Keys.Except(catalog.Select(c => c.Id)).ToList();
        if (missing.Count > 0)
            throw PaymentException.BadRequest("Unknown catalog item id(s): " + string.Join(", ", missing));

        var lines = catalog.Select(c => new OrderItem(
            new CatalogItemOrdered(c.Id, c.Name.Length > 50 ? c.Name[..50] : c.Name,
                string.IsNullOrEmpty(c.PictureUri) ? "-" : c.PictureUri),
            c.Price, wanted[c.Id])).ToList();

        var order = new Order(buyerId, new Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Address("n/a", "n/a", "n/a", "n/a", "n/a"), lines);
        if (Round(order.Total()) <= 0) throw PaymentException.BadRequest("The order total must be positive.");

        _db.Orders.Add(order);
        await _db.SaveChangesAsync(ct);
        return order.Id;
    }

    public async Task<IReadOnlyList<OrderView>> GetMyOrdersAsync(string buyerId, CancellationToken ct)
    {
        var orders = await _db.Orders.AsNoTracking().Include(o => o.OrderItems)
            .Where(o => o.BuyerId == buyerId).OrderByDescending(o => o.Id).ToListAsync(ct);
        var ids = orders.Select(o => o.Id).ToList();
        var payments = await _db.Payments.AsNoTracking().Include(p => p.Refunds)
            .Where(p => ids.Contains(p.OrderId)).ToListAsync(ct);
        return orders.Select(o => ToView(o, payments.FirstOrDefault(p => p.OrderId == o.Id))).ToList();
    }

    // ------------------------------------------------------------------ pay (authorize)

    public async Task<OrderView> PayAsync(string buyerId, int orderId, CardInput? card, string? paymentMethodId, CancellationToken ct)
    {
        var hasCard = card is not null && !string.IsNullOrWhiteSpace(card.Number);
        var hasSaved = !string.IsNullOrWhiteSpace(paymentMethodId);
        if (hasCard == hasSaved)
            throw PaymentException.BadRequest("Provide either card details or the id of a saved card (paymentMethodId), not both and not neither.");
        if (hasCard) SavedCardService.ValidateCard(card);

        using var _ = await _locks.AcquireAsync("order:" + orderId, ct);
        var (order, payment) = await LoadAsync(orderId, ct, buyerId);

        if (order.Status != OrderStatus.AwaitingPayment)
        {
            // a repeated request: the hold already exists, answer with it
            if (payment?.AuthorizationId is not null) return ToView(order, payment);
            throw PaymentException.Conflict($"Order {orderId} is {order.Status} and cannot be paid.");
        }

        CardRequest cardRequest;
        if (hasSaved)
        {
            if (!await _cards.IsUsableAsync(buyerId, paymentMethodId!, ct))
                throw PaymentException.NotFound("No such saved card.");
            cardRequest = new CardRequest { VaultId = paymentMethodId };
        }
        else
        {
            cardRequest = new CardRequest
            {
                Number = SavedCardService.NormalizeNumber(card!.Number!),
                Expiry = card.Expiry,
                SecurityCode = card.SecurityCode,
                Name = string.IsNullOrWhiteSpace(card.Name) ? null : card.Name
            };
        }

        var amount = Round(order.Total());
        if (payment is null)
        {
            payment = new Payment
            {
                OrderId = orderId, Currency = Currency, Amount = amount,
                InvoiceId = $"ESHOP-{orderId}-{Guid.NewGuid().ToString("N")[..10]}"
            };
            _db.Payments.Add(payment);
        }

        // each distinct attempt gets its own PayPal-Request-Id; an attempt whose outcome is unknown is replayed
        // under the SAME id so PayPal still holds exactly one record
        if (!payment.AuthorizeAttemptOpen)
        {
            payment.AuthorizeAttempt++;
            payment.AuthorizeAttemptOpen = true;
            payment.PayPalOrderId = null;
        }
        await _db.SaveChangesAsync(ct);
        var attempt = payment.AuthorizeAttempt;

        try
        {
            if (payment.PayPalOrderId is null)
            {
                payment.PayPalOrderId = await _paypal.CreateOrderAsync(
                    $"{payment.InvoiceId}-create-{attempt}", payment.InvoiceId, Currency, Fmt(amount), ct);
                await _db.SaveChangesAsync(ct);
            }

            var outcome = await _paypal.AuthorizeAsync(payment.PayPalOrderId!, $"{payment.InvoiceId}-authorize-{attempt}", cardRequest, ct);

            payment.AuthorizeAttemptOpen = false;
            if (outcome.PayerActionRequired || outcome.Authorization is null)
            {
                await _db.SaveChangesAsync(ct);
                _logger.LogWarning("Order {OrderId}: PayPal asked for payer approval (status {Status}); not supported", orderId, outcome.Status);
                throw PaymentException.Conflict(
                    "PayPal requires the shopper to approve this payment in a browser (payer action required). " +
                    "This API only supports direct card payments without a challenge; the order remains awaiting payment.");
            }

            var auth = outcome.Authorization;
            if (auth.Amount is { } held && Round(held) != amount)
            {
                _logger.LogError("Order {OrderId}: PayPal held {Held} but total is {Total}; voiding", orderId, held, amount);
                try { await _paypal.VoidAsync(auth.Id, $"{payment.InvoiceId}-void-mismatch-{attempt}", ct); }
                catch (PayPalCallException) { /* reported below; operator can cancel */ }
                await _db.SaveChangesAsync(ct);
                throw PaymentException.Upstream("PayPal held an amount different from the order total; the hold was released.");
            }

            payment.AuthorizationId = auth.Id;
            payment.AuthorizationStatus = auth.Status;
            payment.AuthorizedAmount = auth.Amount ?? amount;
            payment.AuthorizedAt = auth.CreatedAt ?? _clock.GetUtcNow();
            payment.CardBrand = auth.CardBrand;
            payment.CardLastDigits = auth.CardLastDigits;
            order.SetStatus(OrderStatus.Authorized);
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Order {OrderId} authorized ({AuthorizationId})", orderId, auth.Id);
            return ToView(order, payment);
        }
        catch (PayPalCallException ex)
        {
            if (!ex.OutcomeUnknown)
            {
                payment.AuthorizeAttemptOpen = false;
                await _db.SaveChangesAsync(CancellationToken.None);
            }
            throw PaymentFailures.Translate(ex);
        }
    }

    // ------------------------------------------------------------------ fulfil (capture)

    public async Task<OrderView> FulfilAsync(int orderId, CancellationToken ct)
    {
        using var _ = await _locks.AcquireAsync("order:" + orderId, ct);
        var (order, payment) = await LoadAsync(orderId, ct, null);

        if (payment?.CaptureId is not null) return ToView(order, payment);   // already taken
        if (order.Status != OrderStatus.Authorized || payment?.AuthorizationId is null)
            throw PaymentException.Conflict($"Order {orderId} is {order.Status}; only an authorized order can be fulfilled.");

        try
        {
            var now = _clock.GetUtcNow();
            var current = await _paypal.GetAuthorizationAsync(payment.AuthorizationId, ct);
            var status = current.Status ?? "";
            if (status is "VOIDED" or "DENIED")
                throw PaymentException.Conflict($"The PayPal authorization for order {orderId} is {status}; it cannot be captured. Cancel the order and ask the customer to pay again.");

            var captured = status is "CAPTURED" or "PARTIALLY_CAPTURED";
            if (!captured)
            {
                var since = payment.AuthorizedAt ?? current.CreatedAt ?? now;
                var expired = current.Expiration is { } exp && exp <= now;
                if (expired || now - since > HonorPeriod)
                    await RenewAsync(order, payment, since, expired, ct);
            }

            PayPalCapture cap;
            try
            {
                cap = await CaptureAsync(order, payment, ct);
            }
            catch (PayPalCallException ex) when (ex.HasIssue("EXPIRED") && payment.ReauthorizeCount < 3)
            {
                await RenewAsync(order, payment, payment.AuthorizedAt ?? now, true, ct);
                cap = await CaptureAsync(order, payment, ct);
            }

            if (cap.Fee is null || cap.Net is null)
            {
                try { cap = await _paypal.GetCaptureAsync(cap.Id, ct); }
                catch (PayPalCallException ex) { _logger.LogWarning("Order {OrderId}: could not read capture fee/net: {Message}", orderId, ex.Message); }
            }

            if (cap.Status is "DECLINED" or "FAILED")
                throw PaymentException.Rejected($"PayPal did not take the money for order {orderId} (capture {cap.Status}).");

            payment.CaptureId = cap.Id;
            payment.CaptureStatus = cap.Status;
            payment.CapturedAmount = cap.Amount ?? payment.AuthorizedAmount ?? payment.Amount;
            payment.PayPalFee = cap.Fee;
            payment.NetAmount = cap.Net;
            payment.CapturedAt = _clock.GetUtcNow();
            payment.AuthorizationStatus = "CAPTURED";
            order.SetStatus(OrderStatus.Fulfilled);
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Order {OrderId} captured ({CaptureId})", orderId, cap.Id);
            return ToView(order, payment);
        }
        catch (PayPalCallException ex)
        {
            throw PaymentFailures.Translate(ex);
        }
    }

    private Task<PayPalCapture> CaptureAsync(Order order, Payment payment, CancellationToken ct) =>
        _paypal.CaptureAsync(payment.AuthorizationId!, $"{payment.InvoiceId}-capture-{payment.AuthorizationId}",
            payment.Currency, Fmt(payment.AuthorizedAmount ?? payment.Amount), ct);

    /// <summary>Renew a stale authorization. Failure is reported in terms an operator can act on.</summary>
    private async Task RenewAsync(Order order, Payment payment, DateTimeOffset since, bool expired, CancellationToken ct)
    {
        var age = _clock.GetUtcNow() - since;
        var ageText = $"{Math.Floor(age.TotalDays)} day(s) old";
        if (age > MaxReauthAge)
            throw PaymentException.Conflict(
                $"The PayPal authorization for order {order.Id} is {ageText} and can no longer be renewed (PayPal allows renewal only within 29 days). " +
                "Cancel this order and ask the customer to pay again with a new authorization.");
        try
        {
            var n = payment.ReauthorizeCount + 1;
            var renewed = await _paypal.ReauthorizeAsync(payment.AuthorizationId!, $"{payment.InvoiceId}-reauth-{n}",
                payment.Currency, Fmt(payment.AuthorizedAmount ?? payment.Amount), ct);
            if (!string.IsNullOrEmpty(renewed.Id)) payment.AuthorizationId = renewed.Id;
            payment.AuthorizationStatus = renewed.Status;
            payment.AuthorizedAt = _clock.GetUtcNow();
            payment.ReauthorizeCount = n;
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Order {OrderId}: authorization renewed ({AuthorizationId})", order.Id, payment.AuthorizationId);
        }
        catch (PayPalCallException ex) when (!ex.OutcomeUnknown)
        {
            _logger.LogWarning("Order {OrderId}: reauthorization refused: {Message}", order.Id, ex.Message);
            if (!expired) return;    // the hold is still alive: capturing it is better than failing fulfilment
            throw PaymentException.Conflict(
                $"The PayPal authorization for order {order.Id} is {ageText}, has expired and PayPal refused to renew it ({ex.Message}). " +
                "Cancel this order and ask the customer to pay again with a new authorization.");
        }
    }

    // ------------------------------------------------------------------ cancel (void)

    public async Task<OrderView> CancelAsync(int orderId, CancellationToken ct)
    {
        using var _ = await _locks.AcquireAsync("order:" + orderId, ct);
        var (order, payment) = await LoadAsync(orderId, ct, null);

        if (order.Status == OrderStatus.Cancelled) return ToView(order, payment);
        if (order.Status is OrderStatus.Fulfilled or OrderStatus.PartiallyRefunded or OrderStatus.Refunded || payment?.CaptureId is not null)
            throw PaymentException.Conflict($"Order {orderId} has already been fulfilled; the money was taken. Use a refund instead.");

        try
        {
            if (payment?.AuthorizationId is not null)
            {
                try
                {
                    await _paypal.VoidAsync(payment.AuthorizationId, $"{payment.InvoiceId}-void-{payment.AuthorizationId}", ct);
                }
                catch (PayPalCallException ex)
                {
                    // settle against PayPal's record: already voided is the success
                    var now = await _paypal.GetAuthorizationAsync(payment.AuthorizationId, ct);
                    if (now.Status != "VOIDED") throw;
                }
                payment.AuthorizationStatus = "VOIDED";
            }
            order.SetStatus(OrderStatus.Cancelled);
            await _db.SaveChangesAsync(ct);
            return ToView(order, payment);
        }
        catch (PayPalCallException ex)
        {
            throw PaymentFailures.Translate(ex);
        }
    }

    // ------------------------------------------------------------------ refunds

    public async Task<RefundView> RefundAsync(string buyerId, int orderId, string idempotencyKey, decimal? amount, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 128)
            throw PaymentException.BadRequest("idempotencyKey is required (max 128 characters).");

        using var _ = await _locks.AcquireAsync("order:" + orderId, ct);
        var (order, payment) = await LoadAsync(orderId, ct, buyerId);
        if (payment?.CaptureId is null || order.Status is OrderStatus.AwaitingPayment or OrderStatus.Authorized or OrderStatus.Cancelled)
            throw PaymentException.Conflict($"Order {orderId} has no captured payment to refund.");

        var captured = Round(payment.CapturedAmount ?? payment.Amount);
        var row = payment.Refunds.FirstOrDefault(r => r.IdempotencyKey == idempotencyKey);
        if (row is not null && row.Status != RefundStates.Failed && row.Status != RefundStates.Cancelled)
        {
            if (amount is { } a && Round(a) != row.Amount)
                throw PaymentException.Conflict("This idempotencyKey was already used for a refund of a different amount.");
            if (row.PayPalRefundId is not null) return ToView(row);     // done before: that is the success
        }

        var counted = payment.Refunds.Where(r => r != row && r.CountsAgainstCapture).Sum(r => r.Amount);
        var remaining = captured - counted;
        var want = Round(amount ?? (row is { CountsAgainstCapture: true } ? row.Amount : remaining));
        if (want <= 0) throw PaymentException.BadRequest("The refund amount must be positive.");
        if (want > remaining)
            throw PaymentException.Rejected($"Refund of {Fmt(want)} exceeds the refundable balance of {Fmt(remaining)} (captured {Fmt(captured)}).");

        if (row is null)
        {
            row = new PaymentRefund { PaymentId = payment.Id, IdempotencyKey = idempotencyKey, Amount = want, Attempt = 1 };
            payment.Refunds.Add(row);
        }
        else if (!row.CountsAgainstCapture)
        {
            row.Attempt++;                   // the earlier attempt definitively failed: a fresh PayPal request
            row.Amount = want;
            row.Status = RefundStates.Requested;
        }
        await _db.SaveChangesAsync(ct);

        try
        {
            // an unknown outcome stays "Requested" and is replayed under the same PayPal-Request-Id
            var requestId = $"{payment.InvoiceId}-refund-{ShortHash(idempotencyKey)}-{row.Attempt}";
            var refund = await _paypal.RefundAsync(payment.CaptureId, requestId, payment.Currency, Fmt(want), ct);
            row.PayPalRefundId = refund.Id;
            row.Status = refund.Status ?? "COMPLETED";
            await UpdateRefundStateAsync(order, payment, captured);
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Order {OrderId} refund {RefundId} {Status}", orderId, refund.Id, row.Status);
            return ToView(row);
        }
        catch (PayPalCallException ex)
        {
            if (!ex.OutcomeUnknown)
            {
                row.Status = RefundStates.Failed;
                await _db.SaveChangesAsync(CancellationToken.None);
            }
            throw PaymentFailures.Translate(ex);
        }
    }

    private Task UpdateRefundStateAsync(Order order, Payment payment, decimal captured)
    {
        var refunded = payment.Refunds.Where(r => r.CountsAgainstCapture).Sum(r => r.Amount);
        if (refunded >= captured)
        {
            order.SetStatus(OrderStatus.Refunded);
            payment.CaptureStatus = "REFUNDED";
        }
        else if (refunded > 0)
        {
            order.SetStatus(OrderStatus.PartiallyRefunded);
            payment.CaptureStatus = "PARTIALLY_REFUNDED";
        }
        return Task.CompletedTask;
    }

    // ------------------------------------------------------------------ reconciliation

    public async Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        if (to <= from) throw PaymentException.BadRequest("'to' must be after 'from'.");
        var now = _clock.GetUtcNow();
        var effectiveTo = to > now ? now : to;
        var errors = new List<string>();
        var notes = new List<string>();
        var complete = true;
        var windows = 0;
        var pages = 0;
        var txs = new Dictionary<string, PayPalTransaction>();

        if (effectiveTo > from)
        {
            const int maxPagesPerWindow = 500;
            for (var start = from; start < effectiveTo; start = start.AddDays(30))
            {
                var end = start.AddDays(30) < effectiveTo ? start.AddDays(30) : effectiveTo;
                windows++;
                try
                {
                    var page = 1;
                    var totalPages = 1;
                    do
                    {
                        var r = await _paypal.SearchPageAsync(start, end, page, ct);
                        pages++;
                        totalPages = r.TotalPages;
                        foreach (var t in r.Items) txs[t.Id] = t;
                        page++;
                    } while (page <= totalPages && page <= maxPagesPerWindow);
                    if (totalPages > maxPagesPerWindow)
                    {
                        complete = false;
                        errors.Add($"Window {PayPalGateway.Rfc3339(start)}..{PayPalGateway.Rfc3339(end)} has {totalPages} pages; only {maxPagesPerWindow} were read.");
                    }
                }
                catch (PayPalCallException ex) when (ex.HttpStatus == 404 && ex.Message.Contains("not available", StringComparison.OrdinalIgnoreCase))
                {
                    // PayPal reports no data yet for this window (reporting lags live activity): an empty window, not a failure
                    notes.Add($"PayPal has no transaction data yet for {PayPalGateway.Rfc3339(start)}..{PayPalGateway.Rfc3339(end)} (reporting lags live activity by up to a few hours).");
                }
                catch (PayPalCallException ex)
                {
                    complete = false;
                    errors.Add($"Window {PayPalGateway.Rfc3339(start)}..{PayPalGateway.Rfc3339(end)} could not be read: {ex.Message}");
                }
            }
        }

        // eShop's record: captures and refunds
        var payments = await _db.Payments.AsNoTracking().Include(p => p.Refunds).ToListAsync(ct);
        var eshop = new Dictionary<string, (int OrderId, string Kind, DateTimeOffset? At, decimal? Amount)>();
        foreach (var p in payments)
        {
            if (p.CaptureId is not null) eshop[p.CaptureId] = (p.OrderId, "capture", p.CapturedAt, p.CapturedAmount);
            foreach (var r in p.Refunds.Where(r => r.PayPalRefundId is not null))
                eshop[r.PayPalRefundId!] = (p.OrderId, "refund", r.CreatedAt, r.Amount);
        }

        var invoices = payments.Where(p => !string.IsNullOrEmpty(p.InvoiceId)).ToDictionary(p => p.InvoiceId, p => p.OrderId);
        var matched = new List<ReconciliationEntry>();
        var paypalOnly = new List<ReconciliationEntry>();
        var seen = new HashSet<string>();
        foreach (var t in txs.Values.OrderBy(t => t.Date))
        {
            string? key = eshop.ContainsKey(t.Id) ? t.Id : (t.ReferenceId is not null && eshop.ContainsKey(t.ReferenceId) ? t.ReferenceId : null);
            if (key is not null)
            {
                seen.Add(key);
                matched.Add(new ReconciliationEntry(t.Id, t.EventCode, t.Status, t.Amount, t.Currency, t.Date, eshop[key].OrderId, eshop[key].Kind));
            }
            else
            {
                int? oid = t.InvoiceId is not null && invoices.TryGetValue(t.InvoiceId, out var i) ? i : null;
                paypalOnly.Add(new ReconciliationEntry(t.Id, t.EventCode, t.Status, t.Amount, t.Currency, t.Date, oid, null));
            }
        }

        var eshopOnly = new List<ReconciliationEntry>();
        if (complete)   // a gap in PayPal's data would make every missing record look eShop-only
        {
            foreach (var (id, e) in eshop)
            {
                if (seen.Contains(id) || e.At is null || e.At < from || e.At > effectiveTo) continue;
                eshopOnly.Add(new ReconciliationEntry(id, null, null, e.Amount?.ToString(CultureInfo.InvariantCulture),
                    Currency, e.At?.ToString("O", CultureInfo.InvariantCulture), e.OrderId, e.Kind));
            }
        }

        return new ReconciliationReport(from, to, complete, windows, pages, txs.Count, matched, paypalOnly, eshopOnly, errors, notes);
    }

    // ------------------------------------------------------------------ helpers

    private async Task<(Order Order, Payment? Payment)> LoadAsync(int orderId, CancellationToken ct, string? buyerId)
    {
        var order = await _db.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId, ct);
        if (order is null || (buyerId is not null && order.BuyerId != buyerId))
            throw PaymentException.NotFound($"Order {orderId} not found.");
        var payment = await _db.Payments.Include(p => p.Refunds).FirstOrDefaultAsync(p => p.OrderId == orderId, ct);
        return (order, payment);
    }

    private static string ShortHash(string s) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..20].ToLowerInvariant();

    private OrderView ToView(Order o, Payment? p) => new(
        o.Id, o.Status.ToString(), o.OrderDate, Round(o.Total()),
        o.OrderItems.Select(i => new OrderLineView(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList(),
        p is null ? null : new PaymentView(
            o.Status.ToString(), p.Currency, p.Amount, p.PayPalOrderId, p.AuthorizationId, p.AuthorizationStatus, p.AuthorizedAt,
            p.CardBrand, p.CardLastDigits, p.CaptureId, p.CaptureStatus, p.CapturedAmount, p.PayPalFee, p.NetAmount,
            p.Refunds.Where(r => r.CountsAgainstCapture).Sum(r => r.Amount),
            p.Refunds.Where(r => r.Status != RefundStates.Failed || r.PayPalRefundId is not null).Select(ToView).ToList()));

    private static RefundView ToView(PaymentRefund r) => new(r.PayPalRefundId, r.Status, r.Amount, r.IdempotencyKey);
}

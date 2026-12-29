using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public sealed record PayPalTxDto(string? TransactionId, string? ReferenceId, string? EventCode, string? Status, string? Amount, string? Currency, string? Fee, string? InvoiceId, DateTimeOffset? Date, int? OrderId);
public sealed record LocalPaymentDto(int OrderId, string OrderStatus, string? PayPalOrderId, string? AuthorizationId, string? CaptureId, decimal Amount);
public sealed record ReconciliationDto(
    DateTimeOffset From, DateTimeOffset To,
    bool Complete, string? IncompleteReason, int Windows, int WindowsFetched, int PagesFetched, int PayPalTransactions,
    IReadOnlyList<PayPalTxDto> Matched,
    IReadOnlyList<PayPalTxDto> InPayPalNotInEShop,
    IReadOnlyList<LocalPaymentDto> InEShopNotInPayPal,
    string Note);

public sealed class ReconciliationService
{
    private const int MaxWindows = 40;       // ~3 years of 31-day windows (PayPal's history limit)
    private const int MaxPagesPerWindow = 200;
    private static readonly TimeSpan Window = TimeSpan.FromDays(31);

    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly ILogger<ReconciliationService> _logger;

    public ReconciliationService(CatalogContext db, PayPalGateway paypal, ILogger<ReconciliationService> logger)
    {
        _db = db; _paypal = paypal; _logger = logger;
    }

    public async Task<ReconciliationDto> ReconcileAsync(DateTimeOffset from, DateTimeOffset to)
    {
        from = from.ToUniversalTime(); to = to.ToUniversalTime();
        if (to <= from) throw PaymentException.Invalid("'to' must be after 'from'.");

        var windows = new List<(DateTimeOffset S, DateTimeOffset E)>();
        for (var s = from; s < to; s += Window)
        {
            var e = s + Window < to ? s + Window : to;
            windows.Add((s, e));
        }
        if (windows.Count > MaxWindows) throw PaymentException.Invalid($"Range too large: at most {MaxWindows} x 31 days.");

        var txs = new List<PayPalTxDto>();
        var seen = new HashSet<string>();
        int fetched = 0, pages = 0; string? reason = null;
        foreach (var w in windows)
        {
            var start = w.S.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
            var end = w.E.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
            try
            {
                var page = 1; int totalPages;
                do
                {
                    var res = await _paypal.SearchTransactions(start, end, page);
                    pages++;
                    foreach (var d in res.TransactionDetails ?? Array.Empty<PayPalServerSdk.Models.TransactionDetails>())
                    {
                        var i = d.TransactionInfo;
                        if (i is null || (i.TransactionId is not null && !seen.Add(i.TransactionId))) continue;
                        txs.Add(new PayPalTxDto(i.TransactionId, i.PaypalReferenceId, i.TransactionEventCode, i.TransactionStatus,
                            i.TransactionAmount?.Value, i.TransactionAmount?.CurrencyCode, i.FeeAmount?.Value, i.InvoiceId,
                            DateTimeOffset.TryParse(i.TransactionInitiationDate, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt) ? dt : null, null));
                    }
                    totalPages = res.TotalPages ?? 1;
                    page++;
                } while (page <= totalPages && page <= MaxPagesPerWindow);
                if (page <= totalPages) { reason = $"window {start}..{end} exceeds {MaxPagesPerWindow} pages"; break; }
                fetched++;
            }
            catch (PaymentException ex)
            {
                _logger.LogWarning("Reconciliation window {Start}..{End} failed: {Message}", start, end, ex.Message);
                reason = $"window {start}..{end} failed: {ex.Message}";
                break;
            }
        }

        var payments = await _db.Payments.AsNoTracking().ToListAsync();
        var orders = await _db.Orders.AsNoTracking().Where(o => payments.Select(p => p.OrderId).Contains(o.Id)).ToDictionaryAsync(o => o.Id, o => o.Status.ToString());
        var byInvoice = payments.Where(p => p.InvoiceId != null).ToDictionary(p => p.InvoiceId!, p => p.OrderId);
        var byPayPalId = new Dictionary<string, int>();
        foreach (var p in payments)
            foreach (var id in new[] { p.CaptureId, p.AuthorizationId, p.PayPalOrderId }.Where(x => !string.IsNullOrEmpty(x)))
                byPayPalId[id!] = p.OrderId;
        foreach (var r in await _db.PaymentRefunds.AsNoTracking().ToListAsync()) byPayPalId[r.PayPalRefundId] = r.OrderId;

        var matched = new List<PayPalTxDto>();
        var paypalOnly = new List<PayPalTxDto>();
        var matchedOrders = new HashSet<int>();
        foreach (var t in txs)
        {
            int? orderId = null;
            if (t.InvoiceId is not null && byInvoice.TryGetValue(t.InvoiceId, out var io)) orderId = io;
            else if (t.TransactionId is not null && byPayPalId.TryGetValue(t.TransactionId, out var o1)) orderId = o1;
            else if (t.ReferenceId is not null && byPayPalId.TryGetValue(t.ReferenceId, out var o2)) orderId = o2;
            if (orderId is { } oid) { matchedOrders.Add(oid); matched.Add(t with { OrderId = oid }); }
            else paypalOnly.Add(t);
        }

        // eShop payments PayPal never showed in this range (only those created inside it can be expected there).
        var eshopOnly = payments
            .Where(p => p.AuthorizationId != null && p.CreatedAt >= from && p.CreatedAt <= to && !matchedOrders.Contains(p.OrderId))
            .Select(p => new LocalPaymentDto(p.OrderId, orders.GetValueOrDefault(p.OrderId, "?"), p.PayPalOrderId, p.AuthorizationId, p.CaptureId, p.Amount))
            .ToList();

        return new ReconciliationDto(from, to, reason is null, reason, windows.Count, fetched, pages, txs.Count, matched, paypalOnly, eshopOnly,
            "PayPal transaction reporting lags live activity by up to ~3 hours: recent payments may appear in InEShopNotInPayPal until it catches up.");
    }
}

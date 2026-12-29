using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Lines PayPal's own transaction report up against eShop orders and payments.</summary>
public class ReconciliationService
{
    private const int MaxWindowDays = 31;      // PayPal's per-search range limit
    private const int MaxWindows = 36;         // ~3 years, PayPal's history depth
    private const int MaxPagesPerWindow = 200; // safety backstop (500 rows per page)

    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;

    public ReconciliationService(CatalogContext db, PayPalGateway paypal)
    {
        _db = db;
        _paypal = paypal;
    }

    public async Task<ReconciliationReport> ReportAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        from = from.ToUniversalTime();
        to = to.ToUniversalTime();
        if (to <= from) throw new PaymentException(400, "'to' must be later than 'from'.");
        var now = DateTimeOffset.UtcNow;
        string? clamped = null;
        if (to > now) { to = now; clamped = "'to' was in the future and was clamped to now."; }
        if (to <= from) throw new PaymentException(400, "'from' must be in the past.");

        // ---- PayPal side: every window, every page.
        var txs = new List<PayPalTransaction>();
        var pagesRead = 0;
        string? truncated = null;
        string? asOf = null;
        var windowStart = from;
        var windows = 0;
        while (windowStart < to)
        {
            if (++windows > MaxWindows) { truncated = $"Range spans more than {MaxWindows} windows of {MaxWindowDays} days; the rest was not read."; break; }
            var windowEnd = windowStart.AddDays(MaxWindowDays) < to ? windowStart.AddDays(MaxWindowDays) : to;
            var page = 1;
            var totalPages = 1;
            do
            {
                var p = await _paypal.SearchTransactionsAsync(windowStart, windowEnd, page, ct);
                txs.AddRange(p.Transactions);
                totalPages = p.TotalPages;
                asOf = p.LastRefreshed ?? asOf;
                pagesRead++;
                page++;
            } while (page <= totalPages && page <= MaxPagesPerWindow);
            if (page <= totalPages)
                truncated = $"A window of {windowStart:u}..{windowEnd:u} has {totalPages} pages; only {MaxPagesPerWindow} were read.";
            windowStart = windowEnd;
        }

        // ---- eShop side.
        var ids = txs.SelectMany(t => new[] { t.TransactionId, t.ReferenceId }).Where(s => !string.IsNullOrEmpty(s)).Distinct().ToList();
        var payments = await _db.Payments.AsNoTracking().Include(p => p.Refunds).ToListAsync(ct);

        // Index every PayPal-owned id eShop knows -> (order id, what it is).
        var known = new Dictionary<string, (int OrderId, string Kind)>();
        foreach (var p in payments)
        {
            void Add(string? id, string kind) { if (!string.IsNullOrEmpty(id)) known[id] = (p.OrderId, kind); }
            Add(p.PayPalOrderId, "paypal-order");
            Add(p.AuthorizationId, "authorization");
            Add(p.CaptureId, "capture");
            foreach (var r in p.Refunds) Add(r.PayPalRefundId, "refund");
        }

        var matched = new List<ReconciliationTransaction>();
        var paypalOnly = new List<ReconciliationTransaction>();
        var seen = new HashSet<string>();
        foreach (var t in txs)
        {
            string? hit = null;
            (int OrderId, string Kind) v = default;
            if (t.TransactionId is { Length: > 0 } a && known.TryGetValue(a, out v)) hit = $"transaction_id ({v.Kind})";
            else if (t.ReferenceId is { Length: > 0 } b && known.TryGetValue(b, out v)) hit = $"paypal_reference_id ({v.Kind})";

            if (t.TransactionId is not null) seen.Add(t.TransactionId);
            if (t.ReferenceId is not null) seen.Add(t.ReferenceId);
            if (hit is null) paypalOnly.Add(new ReconciliationTransaction(t, null, null));
            else matched.Add(new ReconciliationTransaction(t, v.OrderId, hit));
        }

        // eShop activity in the range that PayPal's report does not show.
        var eshopOnly = new List<LocalOnlyRecord>();
        bool In(DateTimeOffset? d) => d is { } x && x >= from && x <= to;
        foreach (var p in payments)
        {
            if (p.CaptureId is not null && In(p.CapturedAt) && !seen.Contains(p.CaptureId))
                eshopOnly.Add(new LocalOnlyRecord(p.OrderId, "capture", p.CaptureId, p.CapturedAmount, p.CapturedAt, "eShop recorded this capture; PayPal's report has no such transaction."));
            foreach (var r in p.Refunds.Where(r => In(r.CreatedAt) && r.PayPalRefundId is not null && !seen.Contains(r.PayPalRefundId)))
                eshopOnly.Add(new LocalOnlyRecord(p.OrderId, "refund", r.PayPalRefundId!, r.Amount, r.CreatedAt, "eShop recorded this refund; PayPal's report has no such transaction."));
        }

        var note = "PayPal's transaction report lags live activity by up to ~3 hours, so very recent payments may appear under 'eShopOnly' until PayPal catches up; an empty range is a normal sandbox result." +
                   (clamped is null ? "" : " " + clamped);
        return new ReconciliationReport(from, to, truncated is null, pagesRead, truncated, asOf, note,
            txs.Count, matched.Count, matched, paypalOnly, eshopOnly);
    }
}

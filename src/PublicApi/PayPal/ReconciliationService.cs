using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

public record ReconciledItem(string Kind, string? PayPalTransactionId, string? PayPalReferenceId, string? EventCode, string? Status,
    decimal? Amount, string? Currency, int? OrderId, string? EShopId, string? MatchedBy, string? Date, bool PossiblyLagging);

public record ReconciliationReport(DateTimeOffset From, DateTimeOffset To, bool Truncated, int WindowsRead, int PagesRead,
    int PayPalTransactionCount, string Note, IReadOnlyList<ReconciledItem> Matched, IReadOnlyList<ReconciledItem> InPayPalNotInEShop,
    IReadOnlyList<ReconciledItem> InEShopNotInPayPal);

/// <summary>
/// Lists PayPal's own transaction record for a range (every page of every ≤31-day window) and lines it up with eShop
/// orders in both directions. A truncated read says so in the response.
/// </summary>
public class ReconciliationService
{
    private static readonly TimeSpan MaxWindow = TimeSpan.FromDays(31);
    private const int MaxPages = 200;                       // backstop independent of PayPal's cooperation
    private static readonly TimeSpan SearchLag = TimeSpan.FromHours(3);

    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly ILogger<ReconciliationService> _logger;

    public ReconciliationService(CatalogContext db, PayPalGateway paypal, ILogger<ReconciliationService> logger)
    {
        _db = db;
        _paypal = paypal;
        _logger = logger;
    }

    private static readonly System.Text.RegularExpressions.Regex InvoicePattern = new(@"^ESHOP-(\d+)-([0-9a-f]{10})-", System.Text.RegularExpressions.RegexOptions.Compiled);
    /// <summary>Invoice ids we send are ESHOP-{orderId}-{nonce}-{attempt}; the nonce keeps other systems' rows from matching.</summary>
    private static (int OrderId, string Nonce)? ParseInvoice(string? invoice) =>
        invoice is not null && InvoicePattern.Match(invoice) is { Success: true } m ? (int.Parse(m.Groups[1].Value), m.Groups[2].Value) : null;

    public async Task<ReconciliationReport> RunAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        if (to <= from) throw new PaymentException(400, "INVALID_RANGE", "'to' must be after 'from'.");

        var rows = new List<TransactionRow>();
        var truncated = false;
        int windows = 0, pagesRead = 0;

        for (var start = from; start < to && !truncated; start += MaxWindow)
        {
            var end = start + MaxWindow < to ? start + MaxWindow : to;
            windows++;
            var page = 1;
            while (true)
            {
                if (pagesRead >= MaxPages) { truncated = true; break; }
                var result = await _paypal.SearchTransactionsAsync(start, end, page, ct);
                pagesRead++;
                rows.AddRange(result.Rows);
                if (result.Page >= result.TotalPages) break;
                if (result.Page < page) { truncated = true; break; }      // PayPal did not advance: stop, and say so
                page = result.Page + 1;
            }
        }

        // ── eShop side ──
        var payments = await _db.OrderPayments.AsNoTracking().Include(p => p.Refunds).ToListAsync(ct);
        var byCapture = payments.Where(p => p.CaptureId != null).ToDictionary(p => p.CaptureId!, p => p);
        var byRefund = payments.SelectMany(p => p.Refunds.Select(r => (r, p))).ToDictionary(x => x.r.PayPalRefundId, x => x.p);
        var nonces = payments.Select(p => (p.OrderId, p.Nonce)).ToHashSet();

        var matched = new List<ReconciledItem>();
        var paypalOnly = new List<ReconciledItem>();
        var seenCaptures = new HashSet<string>();
        var seenRefunds = new HashSet<string>();

        foreach (var r in rows)
        {
            string? how = null; int? orderId = null; string? eshopId = null;
            if (r.TransactionId is not null && byCapture.TryGetValue(r.TransactionId, out var pc)) { how = "captureId"; orderId = pc.OrderId; eshopId = pc.CaptureId; seenCaptures.Add(r.TransactionId); }
            else if (r.TransactionId is not null && byRefund.TryGetValue(r.TransactionId, out var pr)) { how = "refundId"; orderId = pr.OrderId; eshopId = r.TransactionId; seenRefunds.Add(r.TransactionId); }
            else if (r.ReferenceId is not null && byCapture.TryGetValue(r.ReferenceId, out var pc2)) { how = "captureReference"; orderId = pc2.OrderId; eshopId = pc2.CaptureId; seenCaptures.Add(r.ReferenceId); }
            else if (ParseInvoice(r.InvoiceId) is { } inv && nonces.Contains(inv)) { how = "invoiceId"; orderId = inv.OrderId; }

            var item = new ReconciledItem("paypal", r.TransactionId, r.ReferenceId, r.EventCode, r.Status, r.Amount, r.Currency, orderId, eshopId, how, r.Date, false);
            (how is null ? paypalOnly : matched).Add(item);
        }

        var now = DateTimeOffset.UtcNow;
        var eshopOnly = new List<ReconciledItem>();
        foreach (var p in payments)
        {
            if (p.CaptureId is not null && p.CapturedAt is { } ca && ca >= from && ca <= to && !seenCaptures.Contains(p.CaptureId))
                eshopOnly.Add(new ReconciledItem("capture", null, null, null, p.CaptureStatus, p.CapturedAmount, p.Currency, p.OrderId, p.CaptureId, null, ca.ToString("O"), now - ca < SearchLag));
            foreach (var rf in p.Refunds)
                if (rf.CreatedAt >= from && rf.CreatedAt <= to && !seenRefunds.Contains(rf.PayPalRefundId))
                    eshopOnly.Add(new ReconciledItem("refund", null, null, null, rf.Status, rf.Amount, p.Currency, p.OrderId, rf.PayPalRefundId, null, rf.CreatedAt.ToString("O"), now - rf.CreatedAt < SearchLag));
        }

        var note = "PayPal's transaction search can lag live activity by up to three hours; items flagged possiblyLagging are too recent to judge." +
                   (truncated ? " THE RESULT IS TRUNCATED: PayPal pages were not all read." : "");
        _logger.LogInformation("Reconciliation {From}..{To}: paypal={Count} matched={Matched} paypalOnly={PO} eshopOnly={EO} truncated={Truncated}",
            from, to, rows.Count, matched.Count, paypalOnly.Count, eshopOnly.Count, truncated);
        return new ReconciliationReport(from, to, truncated, windows, pagesRead, rows.Count, note, matched, paypalOnly, eshopOnly);
    }
}

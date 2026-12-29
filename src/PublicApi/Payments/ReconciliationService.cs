using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record ReconciledTransaction(string? TransactionId, string? EventCode, string? Status, decimal? Amount, string? Currency,
    string? InitiatedAt, string? InvoiceId, int? OrderId, string? Matched);
public record UnmatchedEShopRecord(int OrderId, string Kind, string PayPalId, decimal Amount, DateTimeOffset At);
public record ReconciliationWindow(DateTimeOffset From, DateTimeOffset To, int PagesFetched, int TotalPages, bool Ok, string? Error);
public record ReconciliationReport(DateTimeOffset From, DateTimeOffset To, bool Complete,
    IReadOnlyList<ReconciliationWindow> Windows,
    int PayPalTransactionCount,
    IReadOnlyList<ReconciledTransaction> Matched,
    IReadOnlyList<ReconciledTransaction> InPayPalNotInEShop,
    IReadOnlyList<UnmatchedEShopRecord> InEShopNotInPayPal);

/// <summary>Lines PayPal's own transaction record up against eShop orders for a date range (the whole range, every page).</summary>
public class ReconciliationService
{
    // PayPal's transaction search accepts at most 31 days per call.
    private static readonly TimeSpan MaxWindow = TimeSpan.FromDays(30);
    private const int MaxPagesPerWindow = 2000;

    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;

    public ReconciliationService(CatalogContext db, PayPalGateway paypal)
    {
        _db = db;
        _paypal = paypal;
    }

    public static bool TryParseRange(string? from, string? to, out DateTimeOffset start, out DateTimeOffset end, out string error)
    {
        start = end = default;
        error = string.Empty;
        const DateTimeStyles styles = DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal;
        if (!DateTimeOffset.TryParse(from, CultureInfo.InvariantCulture, styles, out start))
        {
            error = "'from' must be an ISO-8601 date-time, e.g. 2026-01-01T00:00:00Z.";
            return false;
        }
        if (!DateTimeOffset.TryParse(to, CultureInfo.InvariantCulture, styles, out end))
        {
            error = "'to' must be an ISO-8601 date-time, e.g. 2026-01-31T00:00:00Z.";
            return false;
        }
        if (end <= start)
        {
            error = "'to' must be after 'from'.";
            return false;
        }
        return true;
    }

    public async Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        var windows = new List<ReconciliationWindow>();
        var transactions = new List<TransactionRecord>();
        var complete = true;

        for (var ws = from; ws < to; ws += MaxWindow)
        {
            var we = ws + MaxWindow < to ? ws + MaxWindow : to;
            var page = 1;
            var totalPages = 1;
            string? error = null;
            try
            {
                do
                {
                    var p = await _paypal.SearchTransactionsAsync(ws, we, page, ct);
                    totalPages = p.TotalPages;
                    transactions.AddRange(p.Transactions);
                    page++;
                } while (page <= totalPages && page <= MaxPagesPerWindow);
                if (page <= totalPages) error = "page limit reached";
            }
            catch (PaymentException ex)
            {
                error = ex.Message;
            }
            var ok = error is null;
            complete &= ok;
            windows.Add(new ReconciliationWindow(ws, we, page - 1, totalPages, ok, error));
        }

        // A transaction can sit on a window boundary: de-duplicate by id.
        transactions = transactions.GroupBy(t => t.TransactionId ?? Guid.NewGuid().ToString()).Select(g => g.First()).ToList();

        // eShop's side: captures and refunds recorded in the range, plus every payment's ids for matching.
        var payments = await _db.Payments.Include(p => p.Refunds).ToListAsync(ct);
        var byTxn = new Dictionary<string, (int OrderId, string Kind, decimal Amount, DateTimeOffset At)>();
        foreach (var p in payments)
        {
            if (p.CaptureId is not null)
                byTxn[p.CaptureId] = (p.OrderId, "capture", p.CapturedAmount ?? p.Amount, p.CapturedAt ?? DateTimeOffset.MinValue);
            foreach (var r in p.Refunds.Where(r => r.PayPalRefundId is not null))
                byTxn[r.PayPalRefundId!] = (p.OrderId, "refund", r.Amount, r.CreatedAt);
        }
        var byInvoice = payments.Where(p => p.InvoiceId is not null).ToList();

        var matched = new List<ReconciledTransaction>();
        var payPalOnly = new List<ReconciledTransaction>();
        var seenEShopIds = new HashSet<string>();
        foreach (var t in transactions)
        {
            int? orderId = null;
            string? how = null;
            if (t.TransactionId is not null && byTxn.TryGetValue(t.TransactionId, out var hit))
            {
                orderId = hit.OrderId; how = "transaction id"; seenEShopIds.Add(t.TransactionId);
            }
            else if (t.ReferenceId is not null && byTxn.TryGetValue(t.ReferenceId, out var refHit))
            {
                orderId = refHit.OrderId; how = "reference id"; seenEShopIds.Add(t.ReferenceId);
            }
            else if (t.InvoiceId is not null && byInvoice.FirstOrDefault(p => string.Equals(p.InvoiceId, t.InvoiceId, StringComparison.OrdinalIgnoreCase)) is { } inv)
            {
                orderId = inv.OrderId; how = "invoice id";
                if (inv.CaptureId is not null) seenEShopIds.Add(inv.CaptureId);
            }
            var row = new ReconciledTransaction(t.TransactionId, t.EventCode, t.Status, t.Amount, t.Currency, t.InitiatedAt, t.InvoiceId, orderId, how);
            (orderId is null ? payPalOnly : matched).Add(row);
        }

        var eshopOnly = new List<UnmatchedEShopRecord>();
        foreach (var (id, v) in byTxn)
        {
            if (v.At < from || v.At >= to) continue;
            if (!seenEShopIds.Contains(id))
                eshopOnly.Add(new UnmatchedEShopRecord(v.OrderId, v.Kind, id, v.Amount, v.At));
        }

        return new ReconciliationReport(from, to, complete, windows, transactions.Count, matched, payPalOnly,
            eshopOnly.OrderBy(e => e.At).ToList());
    }
}

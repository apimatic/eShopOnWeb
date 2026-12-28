using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public sealed record ReconciledLine(string TransactionId, string Kind, int? OrderId, string? EventCode, string? Status, decimal? PayPalAmount,
    decimal? EshopAmount, string? Currency, string? Note);

public sealed record ReconciliationReport(DateTimeOffset From, DateTimeOffset To, bool Complete, bool Truncated, int WindowsRead, int PagesRead,
    int PayPalTransactionCount, IReadOnlyList<ReconciledLine> Matched, IReadOnlyList<ReconciledLine> PayPalOnly,
    IReadOnlyList<ReconciledLine> EshopOnly, IReadOnlyList<ReconciledLine> Mismatched, IReadOnlyList<string> Warnings);

public class ReconciliationService
{
    private static readonly TimeSpan MaxWindow = TimeSpan.FromDays(30);   // PayPal allows 31
    private static readonly TimeSpan ReportingLag = TimeSpan.FromHours(3);
    private const int MaxPages = 400;                                      // safety cap across all windows

    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;

    public ReconciliationService(CatalogContext db, PayPalGateway paypal) { _db = db; _paypal = paypal; }

    public async Task<ReconciliationReport> RunAsync(DateTimeOffset from, DateTimeOffset to)
    {
        if (to <= from) throw new PaymentRuleException(400, "'to' must be after 'from'.");
        if (from < DateTimeOffset.UtcNow.AddYears(-3)) throw new PaymentRuleException(400, "PayPal transaction search reaches back at most 3 years.");

        var warnings = new List<string>();
        var seen = new Dictionary<string, ReportedTransaction>();
        int windows = 0, pages = 0;
        bool complete = true, truncated = false;

        for (var start = from; start < to && complete; start = start.Add(MaxWindow))
        {
            var end = start.Add(MaxWindow) < to ? start.Add(MaxWindow) : to;
            windows++;
            var page = 1;
            while (true)
            {
                if (pages >= MaxPages) { complete = false; truncated = true; warnings.Add($"Stopped after {MaxPages} pages; narrow the date range."); break; }
                ReportPage rp;
                try { rp = await _paypal.SearchTransactions(start, end, page); }
                catch (PayPalException ex)
                {
                    complete = false;
                    warnings.Add($"Window {start:u}..{end:u} page {page} could not be read: {ex.Message}");
                    break;
                }
                pages++;
                foreach (var t in rp.Items) seen[t.Id] = t;   // window edges overlap by a second: dedupe by transaction id
                if (page >= rp.TotalPages) break;
                page++;
            }
        }

        var payments = await _db.OrderPayments.AsNoTracking().Where(p => p.CaptureId != null).ToListAsync();
        var refunds = await _db.OrderRefunds.AsNoTracking().ToListAsync();
        var byCapture = payments.ToDictionary(p => p.CaptureId!);
        var refundsById = refunds.ToDictionary(r => r.PayPalRefundId);

        var matched = new List<ReconciledLine>(); var ppOnly = new List<ReconciledLine>();
        var esOnly = new List<ReconciledLine>(); var mism = new List<ReconciledLine>();
        var consumed = new HashSet<string>();

        foreach (var t in seen.Values.OrderBy(x => x.InitiatedAt))
        {
            if (byCapture.TryGetValue(t.Id, out var pay))
            {
                consumed.Add(t.Id);
                var line = new ReconciledLine(t.Id, "capture", pay.OrderId, t.EventCode, t.Status, t.Amount, pay.CapturedAmount, t.Currency, null);
                if (t.Amount is not null && pay.CapturedAmount is not null && t.Amount != pay.CapturedAmount)
                    mism.Add(line with { Note = "Amount differs between PayPal and eShop" });
                else matched.Add(line);
            }
            else if (refundsById.TryGetValue(t.Id, out var rf))
            {
                consumed.Add(t.Id);
                var line = new ReconciledLine(t.Id, "refund", rf.OrderId, t.EventCode, t.Status, t.Amount, -rf.Amount, t.Currency, null);
                if (t.Amount is not null && Math.Abs(t.Amount.Value) != rf.Amount) mism.Add(line with { Note = "Amount differs between PayPal and eShop" });
                else matched.Add(line);
            }
            else
            {
                // A refund's PayPal reference may point at the capture we know.
                var viaRef = t.ReferenceId is not null && byCapture.TryGetValue(t.ReferenceId, out var rp2) ? rp2 : null;
                ppOnly.Add(new ReconciledLine(t.Id, "paypal-only", viaRef?.OrderId, t.EventCode, t.Status, t.Amount, null, t.Currency,
                    viaRef is null ? "PayPal knows this transaction; no eShop order or refund carries its id" : "Related to an eShop order through its PayPal reference but not recorded in eShop"));
            }
        }

        var cutoff = DateTimeOffset.UtcNow - ReportingLag;
        foreach (var p in payments.Where(p => p.CapturedAt >= from && p.CapturedAt <= to && !consumed.Contains(p.CaptureId!)))
            esOnly.Add(new ReconciledLine(p.CaptureId!, "capture", p.OrderId, null, p.CaptureStatus, null, p.CapturedAmount, p.Currency,
                p.CapturedAt > cutoff ? "pendingReport: captured within PayPal's reporting lag" : complete ? "eShop recorded this capture; PayPal's report has no such transaction" : "not found in the (incomplete) report"));
        foreach (var r in refunds.Where(r => r.CreatedAt >= from && r.CreatedAt <= to && !consumed.Contains(r.PayPalRefundId)))
            esOnly.Add(new ReconciledLine(r.PayPalRefundId, "refund", r.OrderId, null, r.Status, null, -r.Amount, null,
                r.CreatedAt > cutoff ? "pendingReport: refunded within PayPal's reporting lag" : complete ? "eShop recorded this refund; PayPal's report has no such transaction" : "not found in the (incomplete) report"));

        if (seen.Count == 0) warnings.Add("PayPal returned no transactions for this range (its reporting can lag live activity by hours).");
        return new ReconciliationReport(from, to, complete, truncated, windows, pages, seen.Count, matched, ppOnly, esOnly, mism, warnings);
    }
}

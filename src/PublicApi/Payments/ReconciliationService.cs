using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record ReconciledTransaction(string TransactionId, string? ReferenceId, string? EventCode, string? Status, decimal? Amount, string? Currency, decimal? Fee,
    DateTimeOffset? InitiatedAt, string Match, int? OrderId, string? Kind);
public record EShopOnlyPayment(int OrderId, string Kind, string PayPalId, decimal? Amount, DateTimeOffset? At);
public record ReconciliationReport(DateTimeOffset From, DateTimeOffset To, bool Complete, int Windows, int PagesRead, int TransactionsListed,
    IReadOnlyList<string> Incomplete, DateTimeOffset? LastRefreshed, IReadOnlyList<ReconciledTransaction> Transactions,
    IReadOnlyList<EShopOnlyPayment> EShopOnly, int Matched, int PayPalOnly);

/// <summary>Lines PayPal's own transaction record up against eShop orders. Covers the whole range, every page.</summary>
public class ReconciliationService
{
    // PayPal limits one search to 31 days; stay clear of the edge.
    private static readonly TimeSpan Window = TimeSpan.FromDays(30);
    private const int MaxPagesTotal = 400;
    private readonly IPayPalGateway _paypal;
    private readonly CatalogContext _db;

    public ReconciliationService(IPayPalGateway paypal, CatalogContext db)
    {
        _paypal = paypal; _db = db;
    }

    public async Task<ReconciliationReport> ReportAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        if (to <= from) throw PaymentException.Invalid("'to' must be after 'from'.");

        var seen = new Dictionary<string, TxnLine>();
        var incomplete = new List<string>();
        int windows = 0, pages = 0;
        DateTimeOffset? refreshed = null;

        for (var start = from; start < to; start += Window)
        {
            var end = start + Window < to ? start + Window : to;
            windows++;
            var page = 1;
            var totalPages = 1;
            while (page <= totalPages)
            {
                if (pages >= MaxPagesTotal)
                {
                    incomplete.Add($"page ceiling of {MaxPagesTotal} reached in window {start:u}..{end:u}");
                    goto done;
                }
                // A failed page is an error (PaymentException), never a quietly partial report.
                var r = await _paypal.SearchTransactionsAsync(start, end, page, ct);
                pages++;
                refreshed = r.LastRefreshed ?? refreshed;
                totalPages = Math.Max(r.TotalPages, 1);
                foreach (var l in r.Lines)
                    seen[$"{l.TransactionId}|{l.EventCode}|{l.InitiatedAt:O}"] = l; // a transaction id is not unique on its own
                if (r.Lines.Count == 0) break;
                page++;
            }
        }
        done:

        var payments = await _db.OrderPayments.AsNoTracking().Include(p => p.Refunds).ToListAsync(ct);
        // id -> (order id, kind)
        var known = new Dictionary<string, (int OrderId, string Kind)>();
        foreach (var p in payments)
        {
            if (p.PayPalOrderId != null) known[p.PayPalOrderId] = (p.OrderId, "order");
            if (p.AuthorizationId != null) known[p.AuthorizationId] = (p.OrderId, "authorization");
            if (p.CaptureId != null) known[p.CaptureId] = (p.OrderId, "capture");
            foreach (var r in p.Refunds.Where(r => r.PayPalRefundId != null)) known[r.PayPalRefundId!] = (r.OrderId, "refund");
        }

        var lines = new List<ReconciledTransaction>();
        var matchedIds = new HashSet<string>();
        foreach (var l in seen.Values.OrderBy(l => l.InitiatedAt))
        {
            (int OrderId, string Kind) hit = default;
            var ok = known.TryGetValue(l.TransactionId, out hit) || (l.ReferenceId != null && known.TryGetValue(l.ReferenceId, out hit));
            if (ok) { matchedIds.Add(l.TransactionId); if (l.ReferenceId != null) matchedIds.Add(l.ReferenceId); }
            lines.Add(new ReconciledTransaction(l.TransactionId, l.ReferenceId, l.EventCode, l.Status, l.Amount, l.Currency, l.Fee, l.InitiatedAt,
                ok ? "matched" : "paypal_only", ok ? hit.OrderId : null, ok ? hit.Kind : null));
        }

        // eShop's side: payments recorded in the range that PayPal's listing lacks (the listing may lag; an empty PayPal side is not proof).
        var eshopOnly = new List<EShopOnlyPayment>();
        foreach (var p in payments)
        {
            if (p.CaptureId != null && p.CapturedAt >= from && p.CapturedAt < to && !matchedIds.Contains(p.CaptureId))
                eshopOnly.Add(new(p.OrderId, "capture", p.CaptureId, p.CapturedAmount, p.CapturedAt));
            if (p.AuthorizationId != null && p.CaptureId == null && p.AuthorizedAt >= from && p.AuthorizedAt < to && !matchedIds.Contains(p.AuthorizationId))
                eshopOnly.Add(new(p.OrderId, "authorization", p.AuthorizationId, p.Amount, p.AuthorizedAt));
            foreach (var r in p.Refunds.Where(r => r.PayPalRefundId != null && r.CreatedAt >= from && r.CreatedAt < to && !matchedIds.Contains(r.PayPalRefundId!)))
                eshopOnly.Add(new(p.OrderId, "refund", r.PayPalRefundId!, r.Amount, r.CreatedAt));
        }

        return new ReconciliationReport(from, to, incomplete.Count == 0, windows, pages, lines.Count, incomplete, refreshed, lines, eshopOnly,
            lines.Count(l => l.Match == "matched"), lines.Count(l => l.Match == "paypal_only"));
    }
}

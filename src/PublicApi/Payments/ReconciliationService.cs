using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record ReconciledTransaction(string? TransactionId, string? ReferenceId, string? EventCode, string? Status, decimal? Amount, string? Currency,
    decimal? Fee, DateTimeOffset? InitiatedAt, string Match, int? OrderId, string? Kind, bool AmountMismatch);

public record EShopOnlyRecord(int OrderId, string Kind, string PayPalId, decimal Amount, string Currency, DateTimeOffset At);

public record ReconciliationReport(DateTimeOffset From, DateTimeOffset To, bool Complete, string? IncompleteReason, int WindowsCovered, int PagesFetched,
    int PayPalTransactionCount, int MatchedCount, int PayPalOnlyCount, int EShopOnlyCount,
    IReadOnlyList<ReconciledTransaction> PayPalTransactions, IReadOnlyList<EShopOnlyRecord> EShopOnly);

/// <summary>
/// Lines PayPal's own transaction record up against eShop's payments. Covers the whole range: it is cut into
/// windows PayPal accepts (31 days) and every page of every window is read; if a cap or the time budget stops the
/// walk, the report says so (Complete = false) instead of looking whole.
/// </summary>
public sealed class ReconciliationService
{
    private static readonly TimeSpan MaxWindow = TimeSpan.FromDays(31);
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(90);
    private const int MaxPagesPerWindow = 200;

    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly ILogger<ReconciliationService> _log;

    public ReconciliationService(CatalogContext db, PayPalGateway paypal, ILogger<ReconciliationService> log)
    {
        _db = db;
        _paypal = paypal;
        _log = log;
    }

    public async Task<ReconciliationReport> RunAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken requestAborted)
    {
        if (to <= from) throw PaymentException.Invalid("'to' must be after 'from'.");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        var ct = cts.Token;

        var txns = new List<PayPalTransaction>();
        var windows = 0;
        var pages = 0;
        string? incomplete = null;

        for (var start = from; start < to && incomplete is null; start += MaxWindow)
        {
            var end = start + MaxWindow < to ? start + MaxWindow : to;
            windows++;
            var page = 1;
            while (true)
            {
                TransactionPage p;
                try
                {
                    p = await _paypal.SearchTransactionsAsync(start, end, page, ct);
                }
                catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
                {
                    incomplete = $"time budget of {Budget.TotalSeconds:0}s exhausted in window {windows} at page {page}";
                    break;
                }
                catch (PaymentException ex)
                {
                    incomplete = $"PayPal failed in window {windows} at page {page}: {ex.Message}";
                    break;
                }

                pages++;
                txns.AddRange(p.Items);
                if (page >= p.TotalPages) break;
                if (++page > MaxPagesPerWindow)
                {
                    incomplete = $"window {windows} has more than {MaxPagesPerWindow} pages";
                    break;
                }
            }
        }

        // PayPal transactions can be reported again on an overlapping boundary: keep one per transaction id.
        txns = txns.GroupBy(t => t.TransactionId ?? Guid.NewGuid().ToString()).Select(g => g.First()).ToList();

        // eShop's side: every authorization / capture / refund id recorded inside the range.
        var payments = await _db.OrderPayments.Include(p => p.Refunds).ToListAsync(CancellationToken.None);
        var shop = new List<(int OrderId, string Kind, string Id, decimal Amount, string Currency, DateTimeOffset At)>();
        foreach (var p in payments)
        {
            if (p.AuthorizationId is not null && p.AuthorizedAt is { } a) shop.Add((p.OrderId, "authorization", p.AuthorizationId, p.Amount, p.Currency, a));
            if (p.CaptureId is not null && p.CapturedAt is { } c) shop.Add((p.OrderId, "capture", p.CaptureId, p.CapturedAmount ?? p.Amount, p.Currency, c));
            foreach (var r in p.Refunds.Where(r => r.PayPalRefundId is not null))
                shop.Add((p.OrderId, "refund", r.PayPalRefundId!, r.Amount, r.Currency, r.CreatedAt));
        }
        var inRange = shop.Where(s => s.At >= from && s.At <= to).ToList();
        var byId = shop.GroupBy(s => s.Id).ToDictionary(g => g.Key, g => g.First());

        var seen = new HashSet<string>();
        var rows = new List<ReconciledTransaction>();
        foreach (var t in txns)
        {
            (int OrderId, string Kind, string Id, decimal Amount, string Currency, DateTimeOffset At)? hit = null;
            var how = "PayPalOnly";
            if (t.TransactionId is not null && byId.TryGetValue(t.TransactionId, out var direct)) { hit = direct; how = "Matched"; }
            else if (t.ReferenceId is not null && byId.TryGetValue(t.ReferenceId, out var viaRef)) { hit = viaRef; how = "MatchedByReference"; }

            if (hit is { } h) seen.Add(h.Id);
            var mismatch = hit is { } m && t.Amount is { } amt && Math.Abs(amt) != m.Amount && how == "Matched";
            rows.Add(new ReconciledTransaction(t.TransactionId, t.ReferenceId, t.EventCode, t.Status, t.Amount, t.Currency, t.Fee, t.InitiatedAt,
                how, hit?.OrderId, hit?.Kind, mismatch));
        }

        var eshopOnly = inRange.Where(s => !seen.Contains(s.Id)).Select(s => new EShopOnlyRecord(s.OrderId, s.Kind, s.Id, s.Amount, s.Currency, s.At)).ToList();
        _log.LogInformation("Reconciliation {From:u}..{To:u}: {Count} PayPal records, {EShopOnly} eShop-only, complete={Complete}", from, to, rows.Count, eshopOnly.Count, incomplete is null);

        return new ReconciliationReport(from, to, incomplete is null, incomplete, windows, pages, rows.Count,
            rows.Count(r => r.Match != "PayPalOnly"), rows.Count(r => r.Match == "PayPalOnly"), eshopOnly.Count, rows, eshopOnly);
    }
}

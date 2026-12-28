using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public sealed record ReconciledTransaction(string TransactionId, string? EventCode, string? Status, decimal? Amount, string? Currency,
    decimal? Fee, DateTimeOffset? At, int? OrderId, string? Matched);
public sealed record EshopOnlyItem(int OrderId, string Kind, string Id, decimal Amount, DateTimeOffset? At);

public sealed record ReconciliationReport(
    DateTimeOffset From, DateTimeOffset To,
    bool Capped, string? CappedReason, int Windows, int WindowsCompleted, int PagesRead, int PayPalTransactionCount,
    IReadOnlyList<ReconciledTransaction> Matched,
    IReadOnlyList<ReconciledTransaction> PayPalOnly,
    IReadOnlyList<EshopOnlyItem> EshopOnly,
    IReadOnlyList<string> Errors);

/// <summary>Lines PayPal's transaction search up against eShop payments over a whole date range (all pages, all windows).</summary>
public class ReconciliationService
{
    public const int WindowDays = 31;          // PayPal's per-search maximum range
    public const int PageSize = 500;
    public const int MaxPages = 400;           // application cap across the whole report
    public static readonly TimeSpan Budget = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan MaxRange = TimeSpan.FromDays(366);

    private readonly IPayPalGateway _paypal;
    private readonly CatalogContext _db;
    private readonly ILogger<ReconciliationService> _logger;

    public ReconciliationService(IPayPalGateway paypal, CatalogContext db, ILogger<ReconciliationService> logger)
    {
        _paypal = paypal;
        _db = db;
        _logger = logger;
    }

    public async Task<ReconciliationReport> RunAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        if (to <= from) throw new PaymentRuleException(400, "'to' must be later than 'from'.");
        if (to - from > MaxRange) throw new PaymentRuleException(400, $"The range may not exceed {MaxRange.TotalDays:0} days.");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);

        var windows = new List<(DateTimeOffset s, DateTimeOffset e)>();
        for (var s = from; s < to; s = s.AddDays(WindowDays))
            windows.Add((s, s.AddDays(WindowDays) < to ? s.AddDays(WindowDays) : to));

        var seen = new Dictionary<string, TransactionRow>();
        var errors = new List<string>();
        string? cappedReason = null;
        int pages = 0, done = 0;

        foreach (var (s, e) in windows)
        {
            var windowOk = true;
            try
            {
                var page = 1;
                while (true)
                {
                    if (pages >= MaxPages) { cappedReason = $"page cap of {MaxPages} reached"; windowOk = false; break; }
                    var r = await _paypal.SearchTransactionsAsync(s, e, page, PageSize, cts.Token);
                    pages++;
                    foreach (var row in r.Rows) seen.TryAdd(row.TransactionId + "|" + row.EventCode, row);
                    if (page >= r.TotalPages) break;
                    page++;
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                cappedReason = "time budget exhausted";
                windowOk = false;
            }
            catch (PayPalException ex)
            {
                errors.Add($"{s:u}..{e:u}: {ex.Message}");
                _logger.LogWarning("Reconciliation window {Start}..{End} failed: {Message}", s, e, ex.Message);
                windowOk = false;
            }
            if (windowOk) done++;
            if (cappedReason is not null) break;
        }

        var capped = done < windows.Count;
        if (capped && cappedReason is null) cappedReason = "one or more windows could not be read";

        // ---- eShop side
        var payments = await _db.Payments.AsNoTracking().Include(p => p.Refunds).Where(p => p.AuthorizationId != null).ToListAsync(ct);
        var known = new Dictionary<string, (int OrderId, string Kind)>();
        foreach (var p in payments)
        {
            if (p.AuthorizationId is not null) known[p.AuthorizationId] = (p.OrderId, "authorization");
            if (p.CaptureId is not null) known[p.CaptureId] = (p.OrderId, "capture");
            foreach (var r in p.Refunds.Where(r => r.PayPalRefundId is not null)) known[r.PayPalRefundId!] = (r.PaymentId == p.Id ? p.OrderId : 0, "refund");
        }

        var matched = new List<ReconciledTransaction>();
        var paypalOnly = new List<ReconciledTransaction>();
        var seenIds = new HashSet<string>();
        foreach (var row in seen.Values.OrderBy(r => r.InitiatedAt))
        {
            seenIds.Add(row.TransactionId);
            if (row.ReferenceId is not null) seenIds.Add("ref:" + row.ReferenceId);
            var direct = known.TryGetValue(row.TransactionId, out var k1);
            var viaRef = !direct && row.ReferenceId is not null && known.TryGetValue(row.ReferenceId, out k1);
            var rec = new ReconciledTransaction(row.TransactionId, row.EventCode, row.Status, row.Amount, row.Currency, row.Fee, row.InitiatedAt,
                direct || viaRef ? k1.OrderId : null, direct ? $"id:{k1.Kind}" : viaRef ? $"reference:{k1.Kind}" : null);
            (direct || viaRef ? matched : paypalOnly).Add(rec);
        }

        var eshopOnly = new List<EshopOnlyItem>();
        foreach (var p in payments)
        {
            if (p.CaptureId is not null && p.CapturedAt is { } at && at >= from && at < to && !seenIds.Contains(p.CaptureId))
                eshopOnly.Add(new EshopOnlyItem(p.OrderId, "capture", p.CaptureId, p.CapturedAmount ?? 0m, at));
            foreach (var r in p.Refunds)
            {
                if (r.PayPalRefundId is not null && r.CreatedAt >= from && r.CreatedAt < to && !seenIds.Contains(r.PayPalRefundId)
                    && !(p.CaptureId is not null && seenIds.Contains("ref:" + p.CaptureId) && seen.Values.Any(x => x.ReferenceId == p.CaptureId && x.Amount is { } a && Math.Abs(a) == r.Amount)))
                    eshopOnly.Add(new EshopOnlyItem(p.OrderId, "refund", r.PayPalRefundId, r.Amount, r.CreatedAt));
            }
        }

        return new ReconciliationReport(from, to, capped, cappedReason, windows.Count, done, pages, seen.Count, matched, paypalOnly, eshopOnly, errors);
    }
}

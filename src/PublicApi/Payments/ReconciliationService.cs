using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record ReconciledTransaction(string? TransactionId, string? ReferenceId, string? EventCode, DateTimeOffset? InitiatedAt,
    decimal? Amount, string? Currency, string? Status, int? OrderId, string? MatchedOn);

public record EshopOnlyRecord(int OrderId, string Kind, string Id, decimal Amount, DateTimeOffset? At);

public record ReconciliationReport(
    DateTimeOffset From, DateTimeOffset To,
    IReadOnlyList<ReconciledTransaction> PayPalTransactions,
    IReadOnlyList<ReconciledTransaction> InPayPalNotInEshop,
    IReadOnlyList<EshopOnlyRecord> InEshopNotInPayPal,
    int PayPalTransactionCount, int MatchedCount,
    /// <summary>True when any window or page could not be read: the report is then not a complete picture of the range.</summary>
    bool Truncated,
    IReadOnlyList<string> Warnings,
    string? PayPalLastRefreshed);

/// <summary>PayPal's own transaction record for a range, lined up against eShop's payments in both directions.</summary>
public class ReconciliationService
{
    private const int MaxWindowDays = 31;      // PayPal's maximum range per search call
    private const int MaxWindows = 36;         // ~3 years of history
    private const int MaxPagesPerWindow = 200; // x500 per page: backstop against a provider that never stops paging

    private readonly CatalogContext _db;
    private readonly IPayPalGateway _paypal;
    private readonly ILogger<ReconciliationService> _logger;

    public ReconciliationService(CatalogContext db, IPayPalGateway paypal, ILogger<ReconciliationService> logger)
    {
        _db = db;
        _paypal = paypal;
        _logger = logger;
    }

    public async Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        if (from >= to) throw PaymentException.Invalid("'from' must be earlier than 'to'.");
        var warnings = new List<string>();
        var truncated = false;

        var now = DateTimeOffset.UtcNow;
        if (to > now)
        {
            warnings.Add($"'to' is in the future; the range was clamped to {now:u}.");
            to = now;
            if (from >= to) throw PaymentException.Invalid("'from' must be earlier than now.");
        }

        // ---- PayPal's side: every window, every page
        var txs = new List<PayPalTransaction>();
        string? lastRefreshed = null;
        var windows = 0;
        for (var start = from; start < to; )
        {
            if (++windows > MaxWindows)
            {
                truncated = true;
                warnings.Add($"The range is longer than {MaxWindows} x {MaxWindowDays} days; reporting stopped at {start:u}. Narrow the range.");
                break;
            }
            var end = start.AddDays(MaxWindowDays) < to ? start.AddDays(MaxWindowDays) : to;
            try
            {
                var page = 1;
                while (true)
                {
                    var result = await _paypal.SearchTransactionsAsync(start, end, page, ct);
                    txs.AddRange(result.Transactions);
                    lastRefreshed = result.LastRefreshed ?? lastRefreshed;
                    if (page >= result.TotalPages) break;
                    if (++page > MaxPagesPerWindow)
                    {
                        truncated = true;
                        warnings.Add($"Window {start:u}..{end:u} has more than {MaxPagesPerWindow} pages; the rest was not read.");
                        break;
                    }
                }
            }
            catch (PayPalException ex)
            {
                truncated = true;
                warnings.Add($"Window {start:u}..{end:u} could not be read from PayPal: {ex.Message}");
                _logger.LogWarning("Reconciliation window {Start}..{End} failed: {Error}", start, end, ex.Code);
            }
            start = end;
        }

        // De-duplicate across window borders.
        txs = txs.GroupBy(t => (t.TransactionId, t.EventCode)).Select(g => g.First()).ToList();

        // ---- eShop's side
        var candidateIds = txs.SelectMany(t => new[] { t.TransactionId, t.ReferenceId }).Where(s => !string.IsNullOrEmpty(s)).Distinct().ToList();
        var customIds = txs.Select(t => t.CustomField).Where(s => !string.IsNullOrEmpty(s)).Distinct().ToList();
        var byReference = new Dictionary<string, int>();
        foreach (var chunk in customIds.Chunk(500))
        {
            var refs = chunk.ToList();
            foreach (var p in await _db.OrderPayments.Where(p => refs.Contains(p.Reference)).ToListAsync(ct)) byReference[p.Reference] = p.OrderId;
        }

        var byId = new Dictionary<string, (int OrderId, string Kind)>();
        foreach (var chunk in candidateIds.Chunk(500))
        {
            var ids = chunk.ToList();
            foreach (var p in await _db.OrderPayments.Where(p => (p.CaptureId != null && ids.Contains(p.CaptureId))
                         || (p.AuthorizationId != null && ids.Contains(p.AuthorizationId))
                         || (p.PayPalOrderId != null && ids.Contains(p.PayPalOrderId))).ToListAsync(ct))
            {
                if (p.CaptureId != null) byId[p.CaptureId] = (p.OrderId, "capture");
                if (p.AuthorizationId != null) byId[p.AuthorizationId] = (p.OrderId, "authorization");
                if (p.PayPalOrderId != null) byId[p.PayPalOrderId] = (p.OrderId, "paypal-order");
            }
            foreach (var r in await _db.OrderRefunds.Where(r => r.RefundId != null && ids.Contains(r.RefundId)).ToListAsync(ct))
                byId[r.RefundId!] = (r.OrderId, "refund");
        }

        var reconciled = txs.Select(t =>
        {
            (int OrderId, string Kind)? hit = null;
            string? on = null;
            foreach (var id in new[] { t.TransactionId, t.ReferenceId })
                if (id != null && byId.TryGetValue(id, out var h)) { hit = h; on = $"{h.Kind} id"; break; }
            if (hit == null && t.CustomField != null && byReference.TryGetValue(t.CustomField, out var oid))
            { hit = (oid, "custom"); on = "custom field"; }
            return new ReconciledTransaction(t.TransactionId, t.ReferenceId, t.EventCode, t.InitiatedAt, t.Amount, t.Currency, t.Status, hit?.OrderId, on);
        }).OrderBy(t => t.InitiatedAt).ToList();

        // Money-moving eShop records inside the range that PayPal's record does not show.
        var seen = new HashSet<string>(candidateIds!);
        var captures = await _db.OrderPayments.Where(p => p.CaptureId != null && p.CapturedAt >= from && p.CapturedAt < to).ToListAsync(ct);
        var refunds = await _db.OrderRefunds.Where(r => r.RefundId != null && r.CreatedAt >= from && r.CreatedAt < to).ToListAsync(ct);
        var eshopOnly = captures.Where(p => !seen.Contains(p.CaptureId!))
            .Select(p => new EshopOnlyRecord(p.OrderId, "capture", p.CaptureId!, p.CapturedAmount ?? 0, p.CapturedAt))
            .Concat(refunds.Where(r => !seen.Contains(r.RefundId!)).Select(r => new EshopOnlyRecord(r.OrderId, "refund", r.RefundId!, r.Amount, r.CreatedAt)))
            .ToList();

        if (eshopOnly.Count > 0)
            warnings.Add("PayPal's reporting lags live activity: recent eShop records can legitimately be missing from PayPal's record for a while.");

        return new ReconciliationReport(from, to, reconciled, reconciled.Where(t => t.OrderId == null).ToList(), eshopOnly,
            reconciled.Count, reconciled.Count(t => t.OrderId != null), truncated, warnings, lastRefreshed);
    }
}

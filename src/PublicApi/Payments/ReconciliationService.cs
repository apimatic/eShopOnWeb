using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public sealed record ReconciliationEntry(string? TransactionId, string? ReferenceId, string? EventCode, string? Status, decimal? Amount, decimal? Fee,
    string? Currency, DateTimeOffset? InitiatedAt, string? InvoiceId, string Match, int? OrderId, string? MatchedOn);

public sealed record UnmatchedOrder(int OrderId, string OrderStatus, string Reason, string? AuthorizationId, string? CaptureId, IReadOnlyList<string> RefundIds);

public sealed record ReconciliationReport(DateTimeOffset From, DateTimeOffset To, bool Complete, int WindowsSearched, int PagesRead, string? Incomplete,
    int PayPalTransactionCount, int MatchedCount, int PayPalOnlyCount, int EShopOnlyCount,
    IReadOnlyList<ReconciliationEntry> PayPalTransactions, IReadOnlyList<UnmatchedOrder> OrdersMissingAtPayPal);

/// <summary>
/// Lines up PayPal's own transaction record with eShop orders over a date range. PayPal's reporting only allows
/// 31-day windows and pages its answers, so the range is split into windows and every page of every window is read.
/// </summary>
public sealed class ReconciliationService
{
    private static readonly TimeSpan MaxWindow = TimeSpan.FromDays(31) - TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxRange = TimeSpan.FromDays(366);
    private const int MaxPagesPerWindow = 200;   // backstop: 100k transactions per window
    private static readonly Regex InvoicePattern = new(@"^eshop-(\d+)-\d+-([0-9a-f]{10})(-cap)?$", RegexOptions.Compiled);

    private readonly CatalogContext _db;
    private readonly PayPalGateway _gateway;

    public ReconciliationService(CatalogContext db, PayPalGateway gateway) { _db = db; _gateway = gateway; }

    public async Task<ReconciliationReport> ReportAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        if (from >= to) throw PaymentException.BadRequest("'from' must be earlier than 'to'.");
        if (to - from > MaxRange) throw PaymentException.BadRequest("The range may span at most 366 days.");

        var rows = new List<ProcessorTransaction>();
        var windows = 0; var pages = 0; string? incomplete = null;
        for (var start = from; start < to; start += MaxWindow + TimeSpan.FromSeconds(1))
        {
            var end = start + MaxWindow < to ? start + MaxWindow : to;
            windows++;
            var page = 1; var totalPages = 1;
            while (page <= totalPages)
            {
                if (page > MaxPagesPerWindow) { incomplete = $"window {start:u} stopped after {MaxPagesPerWindow} pages"; break; }
                SearchPage result;
                try { result = await _gateway.SearchTransactionsAsync(start, end, page, ct); }
                catch (PaymentException ex)
                {
                    incomplete = $"window {start:u}..{end:u} page {page} failed: {ex.Message}";
                    break;
                }
                rows.AddRange(result.Rows);
                totalPages = result.TotalPages;
                pages++; page++;
            }
        }

        // PayPal's rows can repeat across window edges; keep each transaction once.
        rows = rows.GroupBy(r => r.TransactionId ?? Guid.NewGuid().ToString()).Select(g => g.First()).ToList();

        var ids = rows.SelectMany(r => new[] { r.TransactionId, r.ReferenceId }).Where(s => !string.IsNullOrEmpty(s)).Distinct().ToList();
        var candidates = await _db.OrderPayments.AsNoTracking().Include(p => p.Refunds)
            .Where(p => (p.AuthorizationId != null && ids.Contains(p.AuthorizationId)) || (p.CaptureId != null && ids.Contains(p.CaptureId))
                        || (p.ProcessorOrderId != null && ids.Contains(p.ProcessorOrderId)) || p.Refunds.Any(r => ids.Contains(r.ProcessorRefundId)))
            .ToListAsync(ct);

        var lookup = new Dictionary<string, (int OrderId, string On)>(StringComparer.Ordinal);
        foreach (var p in candidates)
        {
            if (p.AuthorizationId is not null) lookup[p.AuthorizationId] = (p.OrderId, "authorization");
            if (p.CaptureId is not null) lookup[p.CaptureId] = (p.OrderId, "capture");
            if (p.ProcessorOrderId is not null) lookup[p.ProcessorOrderId] = (p.OrderId, "paypal order");
            foreach (var r in p.Refunds) lookup[r.ProcessorRefundId] = (p.OrderId, "refund");
        }

        // An invoice id counts only if it carries the nonce of that order's own payment (the sandbox account is shared and order ids repeat).
        var invoiceOrderIds = rows.Select(r => r.InvoiceId is null ? null : InvoicePattern.Match(r.InvoiceId)).Where(m => m is { Success: true })
            .Select(m => int.Parse(m!.Groups[1].Value)).Distinct().ToList();
        var nonces = await _db.OrderPayments.AsNoTracking().Where(p => invoiceOrderIds.Contains(p.OrderId)).ToDictionaryAsync(p => p.OrderId, p => p.Nonce, ct);
        var matchedOrderIds = new HashSet<int>();
        var entries = new List<ReconciliationEntry>();
        foreach (var r in rows)
        {
            (int OrderId, string On)? hit = null;
            if (r.TransactionId is not null && lookup.TryGetValue(r.TransactionId, out var a)) hit = a;
            else if (r.ReferenceId is not null && lookup.TryGetValue(r.ReferenceId, out var b)) hit = b;
            else if (r.InvoiceId is not null && InvoicePattern.Match(r.InvoiceId) is { Success: true } m && int.TryParse(m.Groups[1].Value, out var oid) && nonces.TryGetValue(oid, out var nonce) && nonce == m.Groups[2].Value)
                hit = (oid, "invoice id");

            if (hit is { } h) matchedOrderIds.Add(h.OrderId);
            entries.Add(new ReconciliationEntry(r.TransactionId, r.ReferenceId, r.EventCode, r.Status, r.Amount, r.Fee, r.Currency, r.InitiatedAt, r.InvoiceId,
                hit is null ? "PayPalOnly" : "Matched", hit?.OrderId, hit?.On));
        }

        // The reverse: orders whose payment activity falls in the range but that PayPal's record does not show.
        var inRange = await _db.OrderPayments.AsNoTracking().Include(p => p.Refunds)
            .Where(p => (p.AuthorizedAt != null && p.AuthorizedAt >= from && p.AuthorizedAt <= to)
                        || (p.CapturedAt != null && p.CapturedAt >= from && p.CapturedAt <= to)
                        || p.Refunds.Any(r => r.CreatedAt >= from && r.CreatedAt <= to))
            .ToListAsync(ct);
        var inRangeIds = inRange.Select(p => p.OrderId).ToList();
        var orderStatuses = await _db.Orders.AsNoTracking().Where(o => inRangeIds.Contains(o.Id)).ToDictionaryAsync(o => o.Id, o => o.Status, ct);
        var missing = inRange.Where(p => !matchedOrderIds.Contains(p.OrderId)).Select(p => new UnmatchedOrder(
            p.OrderId, orderStatuses.GetValueOrDefault(p.OrderId).ToString(),
            "eShop recorded payment activity in this range that PayPal's transaction report does not show (PayPal reporting can lag live activity by up to three hours).",
            p.AuthorizationId, p.CaptureId, p.Refunds.Select(r => r.ProcessorRefundId).ToList())).ToList();

        return new ReconciliationReport(from, to, incomplete is null, windows, pages, incomplete, entries.Count,
            entries.Count(e => e.Match == "Matched"), entries.Count(e => e.Match == "PayPalOnly"), missing.Count, entries, missing);
    }
}

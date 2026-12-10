using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

public sealed record ReconciledTransaction(
    string? TransactionId,
    string? ReferenceId,
    string? InvoiceId,
    string? EventCode,
    string? Status,
    decimal? Amount,
    string? Currency,
    decimal? Fee,
    DateTimeOffset? Date,
    string Match,          // Matched | NotInEShop
    int? OrderId);

public sealed record MissingAtPayPal(int OrderId, string Kind, string PayPalId, decimal? Amount, DateTimeOffset? At, string Note);

public sealed record ReconciliationReport(
    DateTimeOffset From,
    DateTimeOffset To,
    bool Complete,
    IReadOnlyList<string> Warnings,
    int Windows,
    int PagesRead,
    int PayPalTransactionCount,
    int MatchedCount,
    IReadOnlyList<ReconciledTransaction> PayPalTransactions,
    IReadOnlyList<ReconciledTransaction> NotInEShop,
    IReadOnlyList<MissingAtPayPal> NotAtPayPal);

/// <summary>
/// Lines PayPal's transaction search up against eShop's own payment records, in both directions, over the
/// whole range: it splits the range into windows PayPal accepts and walks every page of each.
/// </summary>
public class ReconciliationService
{
    private static readonly TimeSpan MaxWindow = TimeSpan.FromDays(30);
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan ReportingLag = TimeSpan.FromHours(3);
    private const int PageSize = 500;
    private const int MaxPagesPerWindow = 200;
    private const int MaxRange = 366; // days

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
        if (to <= from) throw PaymentException.BadRequest("'to' must be after 'from'.");
        if (to - from > TimeSpan.FromDays(MaxRange)) throw PaymentException.BadRequest($"The range may span at most {MaxRange} days.");

        var warnings = new List<string>();
        var complete = true;
        var rows = new List<TransactionRow>();
        var windows = 0;
        var pagesRead = 0;
        var clock = Stopwatch.StartNew();

        for (var start = from; start < to && complete; start += MaxWindow)
        {
            var end = start + MaxWindow < to ? start + MaxWindow : to;
            windows++;
            var page = 1;
            var totalPages = 1;
            while (page <= totalPages)
            {
                if (clock.Elapsed > Deadline)
                {
                    complete = false;
                    warnings.Add($"Stopped at the {Deadline.TotalSeconds:0}s deadline in window {windows} (page {page} of {totalPages}); the report is partial.");
                    break;
                }
                if (page > MaxPagesPerWindow)
                {
                    complete = false;
                    warnings.Add($"Window {windows} has more than {MaxPagesPerWindow} pages; the report is partial.");
                    break;
                }

                SearchPage result;
                try
                {
                    result = await _paypal.SearchTransactionsAsync(start, end, page, PageSize, ct);
                }
                catch (PayPalGatewayException ex)
                {
                    complete = false;
                    warnings.Add($"PayPal search failed for window {windows} page {page}: {ex.Message}");
                    break;
                }
                pagesRead++;
                rows.AddRange(result.Rows);
                totalPages = Math.Max(1, result.TotalPages);
                page++;
            }
        }

        // PayPal's own record, de-duplicated across window edges.
        rows = rows.GroupBy(r => r.TransactionId ?? Guid.NewGuid().ToString()).Select(g => g.First()).ToList();

        var payments = await _db.OrderPayments.AsNoTracking().ToListAsync(ct);
        var refunds = await _db.PaymentRefunds.AsNoTracking().Where(r => r.PayPalRefundId != null).ToListAsync(ct);

        // Every PayPal id eShop knows, mapped to its order.
        var known = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        void Know(string? id, int orderId) { if (!string.IsNullOrEmpty(id)) known[id] = orderId; }
        foreach (var p in payments)
        {
            Know(p.PayPalOrderId, p.OrderId);
            Know(p.InvoiceId, p.OrderId);
            Know(p.AuthorizationId, p.OrderId);
            Know(p.CaptureId, p.OrderId);
        }
        foreach (var r in refunds) Know(r.PayPalRefundId, r.OrderId);

        var reconciled = rows.Select(r =>
        {
            int? orderId = null;
            if (r.TransactionId is not null && known.TryGetValue(r.TransactionId, out var o1)) orderId = o1;
            else if (r.ReferenceId is not null && known.TryGetValue(r.ReferenceId, out var o2)) orderId = o2;
            else if (r.InvoiceId is not null && known.TryGetValue(r.InvoiceId, out var o3)) orderId = o3;
            return new ReconciledTransaction(r.TransactionId, r.ReferenceId, r.InvoiceId, r.EventCode, r.Status,
                r.Amount, r.Currency, r.Fee, r.Date, orderId is null ? "NotInEShop" : "Matched", orderId);
        }).ToList();

        // eShop -> PayPal: money movements eShop recorded in the range that PayPal's record lacks.
        var paypalIds = new HashSet<string>(
            rows.SelectMany(r => new[] { r.TransactionId, r.ReferenceId }).Where(s => !string.IsNullOrEmpty(s))!,
            StringComparer.OrdinalIgnoreCase);
        var notAtPayPal = new List<MissingAtPayPal>();
        var now = DateTimeOffset.UtcNow;
        foreach (var p in payments.Where(p => p.CaptureId is not null && p.CapturedAt >= from && p.CapturedAt < to))
        {
            if (paypalIds.Contains(p.CaptureId!)) continue;
            notAtPayPal.Add(new MissingAtPayPal(p.OrderId, "capture", p.CaptureId!, p.CapturedAmount, p.CapturedAt,
                now - p.CapturedAt < ReportingLag
                    ? "Within PayPal's reporting lag; may simply not be reported yet."
                    : "Not present in PayPal's transaction record."));
        }
        foreach (var r in refunds.Where(r => r.CreatedAt >= from && r.CreatedAt < to))
        {
            if (paypalIds.Contains(r.PayPalRefundId!)) continue;
            notAtPayPal.Add(new MissingAtPayPal(r.OrderId, "refund", r.PayPalRefundId!, r.Amount, r.CreatedAt,
                now - r.CreatedAt < ReportingLag
                    ? "Within PayPal's reporting lag; may simply not be reported yet."
                    : "Not present in PayPal's transaction record."));
        }
        if (!complete) warnings.Add("Because the PayPal listing is partial, 'notAtPayPal' may include items that exist at PayPal.");

        _logger.LogInformation("Reconciled {From}..{To}: {Windows} windows, {Pages} pages, {Rows} PayPal rows, complete={Complete}",
            from, to, windows, pagesRead, rows.Count, complete);

        return new ReconciliationReport(from, to, complete, warnings, windows, pagesRead, reconciled.Count,
            reconciled.Count(r => r.Match == "Matched"), reconciled,
            reconciled.Where(r => r.Match == "NotInEShop").ToList(), notAtPayPal);
    }
}

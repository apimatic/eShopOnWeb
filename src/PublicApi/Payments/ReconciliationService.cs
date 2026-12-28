using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class ReconTransaction
{
    public string? TransactionId { get; set; }
    public string? ReferenceId { get; set; }
    public string? EventCode { get; set; }
    public string? Status { get; set; }
    public string? Amount { get; set; }
    public string? Currency { get; set; }
    public string? Fee { get; set; }
    public string? InvoiceId { get; set; }
    public string? InitiatedAt { get; set; }
    public int? OrderId { get; set; }
}

public class ReconEshopRecord
{
    public int OrderId { get; set; }
    public string Kind { get; set; } = string.Empty;
    public string? PayPalId { get; set; }
    public decimal? Amount { get; set; }
    public string? Status { get; set; }
    public DateTimeOffset? At { get; set; }
    public string? Note { get; set; }
}

public class ReconMatch
{
    public int OrderId { get; set; }
    public string Kind { get; set; } = string.Empty;
    public string? PayPalId { get; set; }
    public string? PayPalAmount { get; set; }
    public decimal? EshopAmount { get; set; }
    public bool AmountMatches { get; set; }
}

public class ReconciliationReport
{
    public DateTimeOffset From { get; set; }
    public DateTimeOffset To { get; set; }
    public int WindowsSearched { get; set; }
    public int PagesFetched { get; set; }
    public int PayPalTransactionCount { get; set; }
    /// <summary>True when the page guard stopped the search before PayPal's last page.</summary>
    public bool Truncated { get; set; }
    public string? PayPalLastRefreshed { get; set; }
    public string Note { get; set; } = string.Empty;
    public List<ReconMatch> Matched { get; set; } = new();
    /// <summary>PayPal knows about it, eShop does not.</summary>
    public List<ReconTransaction> MissingInEshop { get; set; } = new();
    /// <summary>eShop recorded it, PayPal's report does not show it (it may simply not have been reported yet).</summary>
    public List<ReconEshopRecord> MissingAtPayPal { get; set; } = new();
}

public class ReconciliationService
{
    private static readonly TimeSpan MaxWindow = TimeSpan.FromDays(31);
    private const int MaxPages = 2000;
    private static readonly Regex InvoicePattern = new(@"^(eshop-\d+-[0-9a-f]{8})(?:-r\d+)?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly TimeProvider _clock;
    private readonly ILogger<ReconciliationService> _logger;

    public ReconciliationService(CatalogContext db, PayPalGateway paypal, TimeProvider clock, ILogger<ReconciliationService> logger)
    {
        _db = db; _paypal = paypal; _clock = clock; _logger = logger;
    }

    public async Task<ReconciliationReport> ReportAsync(DateTimeOffset from, DateTimeOffset to)
    {
        if (to <= from) throw PaymentException.BadRequest("'to' must be after 'from'.");
        var now = _clock.GetUtcNow();
        var effectiveTo = to > now ? now : to;
        if (effectiveTo <= from) throw PaymentException.BadRequest("The range lies entirely in the future.");

        var report = new ReconciliationReport { From = from, To = to };
        var transactions = new List<ReconTransaction>();
        var seen = new HashSet<string>();

        // PayPal serves at most 31 days per search: walk the range window by window, page by page.
        for (var start = from; start < effectiveTo && !report.Truncated; start += MaxWindow)
        {
            var end = start + MaxWindow < effectiveTo ? start + MaxWindow : effectiveTo;
            report.WindowsSearched++;
            var page = 1;
            int totalPages;
            do
            {
                var result = await _paypal.SearchTransactionsAsync(start, end, page);
                report.PagesFetched++;
                totalPages = result.TotalPages ?? 1;
                report.PayPalLastRefreshed = result.LastRefreshedDatetime ?? report.PayPalLastRefreshed;
                foreach (var d in result.TransactionDetails ?? [])
                {
                    var i = d.TransactionInfo;
                    if (i is null) continue;
                    var key = i.TransactionId ?? Guid.NewGuid().ToString();
                    if (!seen.Add(key)) continue;   // window edges can repeat a row
                    transactions.Add(new ReconTransaction
                    {
                        TransactionId = i.TransactionId,
                        ReferenceId = i.PaypalReferenceId,
                        EventCode = i.TransactionEventCode,
                        Status = i.TransactionStatus,
                        Amount = i.TransactionAmount?.Value,
                        Currency = i.TransactionAmount?.CurrencyCode,
                        Fee = i.FeeAmount?.Value,
                        InvoiceId = i.InvoiceId,
                        InitiatedAt = i.TransactionInitiationDate,
                    });
                }
                page++;
                if (report.PagesFetched >= MaxPages && page <= totalPages) { report.Truncated = true; break; }
            } while (page <= totalPages);
        }
        report.PayPalTransactionCount = transactions.Count;

        // eShop's side: everything we recorded whose PayPal activity falls in the range.
        var payments = await _db.Payments.Include(p => p.Refunds).AsNoTracking().ToListAsync();
        var records = new List<ReconEshopRecord>();
        bool In(DateTimeOffset? t) => t is not null && t >= from && t <= to;
        foreach (var p in payments)
        {
            if (p.AuthorizationId is not null && In(p.AuthorizationCreatedAt))
                records.Add(new ReconEshopRecord { OrderId = p.OrderId, Kind = "authorization", PayPalId = p.AuthorizationId, Amount = p.Amount, Status = p.AuthorizationStatus, At = p.AuthorizationCreatedAt });
            if (p.CaptureId is not null && In(p.CapturedAt))
                records.Add(new ReconEshopRecord { OrderId = p.OrderId, Kind = "capture", PayPalId = p.CaptureId, Amount = p.CapturedAmount, Status = p.CaptureStatus, At = p.CapturedAt });
            foreach (var r in p.Refunds.Where(r => r.PayPalRefundId is not null && In(r.CreatedAt)))
                records.Add(new ReconEshopRecord { OrderId = p.OrderId, Kind = "refund", PayPalId = r.PayPalRefundId, Amount = r.Amount, Status = r.Status, At = r.CreatedAt });
        }

        var refToOrder = payments.Where(p => !string.IsNullOrEmpty(p.Reference)).ToDictionary(p => p.Reference, p => p.OrderId, StringComparer.OrdinalIgnoreCase);
        var byId = new Dictionary<string, ReconTransaction>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in transactions)
        {
            if (!string.IsNullOrEmpty(t.TransactionId)) byId[t.TransactionId] = t;
            var m = InvoicePattern.Match(t.InvoiceId ?? string.Empty);
            if (m.Success && refToOrder.TryGetValue(m.Groups[1].Value, out var oid)) t.OrderId = oid;
        }

        var matchedTx = new HashSet<ReconTransaction>();
        foreach (var rec in records)
        {
            ReconTransaction? tx = null;
            if (rec.PayPalId is not null && byId.TryGetValue(rec.PayPalId, out var direct)) tx = direct;
            tx ??= transactions.FirstOrDefault(t => t.ReferenceId == rec.PayPalId && rec.PayPalId is not null && !matchedTx.Contains(t));

            if (tx is null)
            {
                rec.Note = "Not present in PayPal's transaction report for this range (PayPal reporting can lag live activity).";
                report.MissingAtPayPal.Add(rec);
                continue;
            }
            matchedTx.Add(tx);
            var paypalAmount = PayPalGateway.ParseAmount(tx.Amount);
            report.Matched.Add(new ReconMatch
            {
                OrderId = rec.OrderId, Kind = rec.Kind, PayPalId = tx.TransactionId, PayPalAmount = tx.Amount, EshopAmount = rec.Amount,
                AmountMatches = paypalAmount is not null && rec.Amount is not null && Math.Abs(paypalAmount.Value) == Math.Abs(rec.Amount.Value),
            });
        }

        var knownOrders = payments.Select(p => p.OrderId).ToHashSet();
        var knownIds = payments.SelectMany(p => new[] { p.AuthorizationId, p.CaptureId }.Concat(p.Refunds.Select(r => r.PayPalRefundId)))
            .Where(x => x is not null).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var t in transactions.Where(t => !matchedTx.Contains(t)))
        {
            var known = (t.TransactionId is not null && knownIds.Contains(t.TransactionId))
                        || (t.ReferenceId is not null && knownIds.Contains(t.ReferenceId))
                        || (t.OrderId is not null && knownOrders.Contains(t.OrderId.Value));
            if (!known) report.MissingInEshop.Add(t);
        }

        report.Note = transactions.Count == 0
            ? "PayPal returned no transactions for this range; its reporting lags live activity by up to a few hours."
            : "Compared PayPal's transaction report with eShop orders.";
        _logger.LogInformation("Reconciliation {From}..{To}: {Tx} PayPal rows, {Matched} matched, {MissingEshop} missing in eShop, {MissingPayPal} missing at PayPal",
            from, to, transactions.Count, report.Matched.Count, report.MissingInEshop.Count, report.MissingAtPayPal.Count);
        return report;
    }
}

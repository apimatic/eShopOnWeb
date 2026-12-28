using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using PayPalServerSdk.Models;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record PayPalTxn(string? TransactionId, string? ReferenceId, string? ReferenceType, decimal? Amount, string? Currency,
    string? Status, string? EventCode, string? Date, string? InvoiceId, string? CustomField, int? OrderIdHint);
public record EshopTxn(int OrderId, string Kind, string? PayPalId, decimal Amount, string Currency, string State, DateTimeOffset At);
public record ReconciliationEntry(string Kind, string Detail, PayPalTxn? PayPal, EshopTxn? Eshop);
public record TruncatedWindow(string From, string To, int LastPage, int? TotalPages, string Reason);

public class ReconciliationResult
{
    public string From { get; set; } = "";
    public string To { get; set; } = "";
    /// <summary>False when any window stopped before PayPal's last page - the report is then partial.</summary>
    public bool IsComplete { get; set; }
    public List<TruncatedWindow> TruncatedWindows { get; set; } = new();
    public int WindowsSearched { get; set; }
    public int PayPalTransactionCount { get; set; }
    public int EshopTransactionCount { get; set; }
    /// <summary>eShop records younger than this are not yet in PayPal's reporting and are never reported as missing.</summary>
    public string PendingIndexingAfter { get; set; } = "";
    public List<ReconciliationEntry> Matched { get; set; } = new();
    public List<ReconciliationEntry> Mismatches { get; set; } = new();
    public List<EshopTxn> PendingIndexing { get; set; } = new();
}

public class ReconciliationService
{
    private const int PageSize = 500;
    private const int MaxPagesPerWindow = 200;
    private const int MaxWindows = 120;
    private static readonly TimeSpan Window = TimeSpan.FromDays(30); // PayPal allows at most 31 days per search
    private static readonly TimeSpan IndexingLag = TimeSpan.FromHours(3);

    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly TimeProvider _clock;
    private readonly ILogger<ReconciliationService> _logger;

    public ReconciliationService(CatalogContext db, PayPalGateway paypal, TimeProvider clock, ILogger<ReconciliationService> logger)
    {
        _db = db; _paypal = paypal; _clock = clock; _logger = logger;
    }

    public async Task<ReconciliationResult> RunAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        from = Floor(from.ToUniversalTime());
        to = Floor(to.ToUniversalTime());
        if (to <= from) throw PaymentException.Invalid("'to' must be after 'from'.");
        var now = _clock.GetUtcNow();
        var result = new ReconciliationResult { From = Fmt(from), To = Fmt(to), IsComplete = true, PendingIndexingAfter = Fmt(now - IndexingLag) };

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));

        // ---- PayPal side: every window, every page
        var windows = new List<(DateTimeOffset S, DateTimeOffset E)>();
        for (var s = from; s < to; s += Window) windows.Add((s, s + Window < to ? s + Window : to));
        if (windows.Count > MaxWindows) throw PaymentException.Invalid($"The range is too long; at most {MaxWindows * 30} days per request.");

        var txns = new List<PayPalTxn>();
        foreach (var (s, e) in windows)
        {
            result.WindowsSearched++;
            var page = 1;
            while (true)
            {
                SearchResponse resp;
                try { resp = await _paypal.SearchTransactions(Fmt(s), Fmt(e), page, PageSize, deadline.Token); }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    result.IsComplete = false;
                    result.TruncatedWindows.Add(new TruncatedWindow(Fmt(s), Fmt(e), page - 1, null, "time budget exhausted"));
                    break;
                }
                var details = resp.TransactionDetails ?? [];
                foreach (var d in details)
                {
                    var i = d.TransactionInfo;
                    if (i == null) continue;
                    var custom = $"{i.CustomField} {i.InvoiceId}";
                    txns.Add(new PayPalTxn(i.TransactionId, i.PaypalReferenceId, i.PaypalReferenceIdType?.Value,
                        ParseDec(i.TransactionAmount?.Value), i.TransactionAmount?.CurrencyCode, i.TransactionStatus,
                        i.TransactionEventCode, i.TransactionInitiationDate, i.InvoiceId, i.CustomField, ParseOrderHint(custom)));
                }
                var total = resp.TotalPages;
                if (details.Count == 0 || total == null || page >= total) break;
                if (page >= MaxPagesPerWindow)
                {
                    result.IsComplete = false;
                    result.TruncatedWindows.Add(new TruncatedWindow(Fmt(s), Fmt(e), page, total, "page safety limit reached"));
                    break;
                }
                page++;
            }
        }
        // the same transaction may show in two adjacent windows at the boundary
        txns = txns.GroupBy(t => t.TransactionId ?? Guid.NewGuid().ToString()).Select(g => g.First()).ToList();
        result.PayPalTransactionCount = txns.Count;

        // ---- eShop side: captures and refunds recorded in the range
        var payments = await _db.Payments.AsNoTracking().Include(p => p.Refunds)
            .Where(p => p.CaptureId != null || p.Refunds.Any()).ToListAsync(ct);
        var eshop = new List<EshopTxn>();
        foreach (var p in payments)
        {
            if (p.CaptureId != null && p.CapturedAt is { } c && c >= from && c < to)
                eshop.Add(new EshopTxn(p.OrderId, "CAPTURE", p.CaptureId, p.CapturedAmount ?? p.Amount, p.Currency, p.CaptureStatus ?? p.State.ToString(), c));
            foreach (var r in p.Refunds.Where(r => r.RefundId != null && r.CreatedAt >= from && r.CreatedAt < to))
                eshop.Add(new EshopTxn(p.OrderId, "REFUND", r.RefundId, -r.Amount, p.Currency, r.Status, r.CreatedAt));
        }
        result.EshopTransactionCount = eshop.Count;

        var byId = eshop.Where(e => e.PayPalId != null).GroupBy(e => e.PayPalId!).ToDictionary(g => g.Key, g => g.First());
        var seen = new HashSet<string>();
        var knownOrders = (await _db.Payments.AsNoTracking().Select(p => p.OrderId).ToListAsync(ct)).ToHashSet();

        // ---- line them up, both directions
        foreach (var t in txns)
        {
            if (t.TransactionId != null && byId.TryGetValue(t.TransactionId, out var e))
            {
                seen.Add(t.TransactionId);
                if (t.Amount != null && Math.Abs(t.Amount.Value) != Math.Abs(e.Amount))
                    result.Mismatches.Add(new ReconciliationEntry("AMOUNT_MISMATCH", $"PayPal {t.Amount} {t.Currency} vs eShop {e.Amount} {e.Currency}", t, e));
                else if (t.Currency != null && !string.Equals(t.Currency, e.Currency, StringComparison.OrdinalIgnoreCase))
                    result.Mismatches.Add(new ReconciliationEntry("AMOUNT_MISMATCH", $"currency PayPal {t.Currency} vs eShop {e.Currency}", t, e));
                else
                    result.Matched.Add(new ReconciliationEntry("MATCHED", "", t, e));
            }
            else
            {
                var detail = t.OrderIdHint is int n
                    ? (knownOrders.Contains(n) ? $"PayPal transaction references eShop order {n}, but eShop has no capture/refund with this id" : $"PayPal transaction references eShop order {n}, which does not exist")
                    : "PayPal transaction has no eShop counterpart";
                result.Mismatches.Add(new ReconciliationEntry("PAYPAL_ONLY", detail, t, null));
            }
        }

        var cutoff = now - IndexingLag;
        foreach (var e in eshop.Where(e => e.PayPalId == null || !seen.Contains(e.PayPalId)))
        {
            if (e.At > cutoff) { result.PendingIndexing.Add(e); continue; }
            if (!result.IsComplete) continue; // cannot prove absence from a partial read
            result.Mismatches.Add(new ReconciliationEntry("ESHOP_ONLY", "eShop recorded this payment event but PayPal's transaction report for the range has no such transaction", null, e));
        }
        _logger.LogInformation("Reconciliation {From}..{To}: {PayPal} PayPal txns, {Eshop} eShop txns, {Mismatches} mismatches, complete={Complete}",
            result.From, result.To, txns.Count, eshop.Count, result.Mismatches.Count, result.IsComplete);
        return result;
    }

    private static DateTimeOffset Floor(DateTimeOffset d) => new(d.Year, d.Month, d.Day, d.Hour, d.Minute, d.Second, TimeSpan.Zero);
    private static string Fmt(DateTimeOffset d) => d.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
    private static decimal? ParseDec(string? s) => decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;

    private static int? ParseOrderHint(string text)
    {
        var i = text.IndexOf("ESHOP-", StringComparison.OrdinalIgnoreCase);
        if (i < 0) return null;
        var digits = new string(text.Skip(i + 6).TakeWhile(char.IsDigit).ToArray());
        return int.TryParse(digits, out var n) ? n : null;
    }
}

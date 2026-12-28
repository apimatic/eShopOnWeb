using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class PayPalTransactionView
{
    public string? TransactionId { get; set; }
    public string? ReferenceId { get; set; }
    public string? ReferenceIdType { get; set; }
    public string? InvoiceId { get; set; }
    public string? CustomField { get; set; }
    public string? EventCode { get; set; }
    public string? Status { get; set; }
    public string? Amount { get; set; }
    public string? Currency { get; set; }
    public string? InitiatedAt { get; set; }
    public int? OrderId { get; set; }
}

public class EshopPaymentEntry
{
    public int OrderId { get; set; }
    public string Kind { get; set; } = string.Empty;     // authorization | capture | refund
    public string PayPalId { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public DateTimeOffset At { get; set; }
}

public class ReconciliationReport
{
    public DateTimeOffset From { get; set; }
    public DateTimeOffset To { get; set; }
    /// <summary>False when the walk stopped at a cap or a window failed: the lists are then partial.</summary>
    public bool Complete { get; set; } = true;
    public List<string> Warnings { get; set; } = new();
    public int WindowsQueried { get; set; }
    public int PagesFetched { get; set; }
    public int PayPalTransactionCount { get; set; }
    public int EshopEntryCount { get; set; }
    /// <summary>PayPal reporting can lag live activity by hours; an empty or short range may be expected.</summary>
    public bool ReportingMayLag { get; set; }
    public List<PayPalTransactionView> Matched { get; set; } = new();
    public List<PayPalTransactionView> InPayPalNotInEshop { get; set; } = new();
    public List<EshopPaymentEntry> InEshopNotInPayPal { get; set; } = new();
}

/// <summary>Lines PayPal's own transaction record up against eShop orders, in both directions.</summary>
public class ReconciliationService
{
    private const int MaxWindowDays = 31;        // PayPal's per-call limit on the date range
    private const int PageSize = 500;
    private const int MaxPagesPerWindow = 200;
    private const int MaxWindows = 24;

    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;

    public ReconciliationService(CatalogContext db, PayPalGateway paypal)
    {
        _db = db;
        _paypal = paypal;
    }

    public static bool TryParseRange(string? from, string? to, out DateTimeOffset f, out DateTimeOffset t)
    {
        f = t = default;
        return DateTimeOffset.TryParse(from, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out f)
               && DateTimeOffset.TryParse(to, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out t);
    }

    public async Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from, DateTimeOffset to)
    {
        from = from.ToUniversalTime();
        to = to.ToUniversalTime();
        if (to <= from) throw PaymentException.BadRequest("'to' must be after 'from'.");
        var windowCount = (int)Math.Ceiling((to - from).TotalDays / MaxWindowDays);
        if (windowCount > MaxWindows) throw PaymentException.BadRequest($"The range may span at most {MaxWindows * MaxWindowDays} days.");

        var report = new ReconciliationReport { From = from, To = to, ReportingMayLag = to > DateTimeOffset.UtcNow.AddHours(-3) };

        // ---- PayPal's record: every window, every page ----
        var transactions = new List<PayPalTransactionView>();
        for (var start = from; start < to; start = start.AddDays(MaxWindowDays))
        {
            var end = start.AddDays(MaxWindowDays) < to ? start.AddDays(MaxWindowDays) : to;
            report.WindowsQueried++;
            var page = 1;
            while (true)
            {
                if (page > MaxPagesPerWindow)
                {
                    report.Complete = false;
                    report.Warnings.Add($"Window {start:u}..{end:u} was cut at {MaxPagesPerWindow} pages; narrow the range.");
                    break;
                }
                PayPalServerSdk.Models.SearchResponse result;
                try
                {
                    result = await _paypal.SearchTransactions(Iso(start), Iso(end), page, PageSize);
                }
                catch (PaymentException ex)
                {
                    report.Complete = false;
                    report.Warnings.Add($"PayPal search failed for window {start:u}..{end:u} at page {page}: {ex.Message}");
                    break;
                }
                report.PagesFetched++;
                foreach (var d in result.TransactionDetails ?? [])
                {
                    var i = d.TransactionInfo;
                    if (i is null) continue;
                    transactions.Add(new PayPalTransactionView
                    {
                        TransactionId = i.TransactionId,
                        ReferenceId = i.PaypalReferenceId,
                        ReferenceIdType = i.PaypalReferenceIdType?.ToString(),
                        InvoiceId = i.InvoiceId,
                        CustomField = i.CustomField,
                        EventCode = i.TransactionEventCode,
                        Status = i.TransactionStatus,
                        Amount = i.TransactionAmount?.Value,
                        Currency = i.TransactionAmount?.CurrencyCode,
                        InitiatedAt = i.TransactionInitiationDate,
                    });
                }
                var totalPages = result.TotalPages ?? 1;
                if (page >= totalPages) break;
                page++;
            }
        }
        report.PayPalTransactionCount = transactions.Count;

        // ---- eShop's record ----
        var payments = await _db.OrderPayments.AsNoTracking().ToListAsync();
        var refunds = await _db.OrderRefunds.AsNoTracking().ToListAsync();
        var entries = new List<EshopPaymentEntry>();
        foreach (var p in payments)
        {
            if (p.AuthorizationId is not null && p.AuthorizedAt is { } a && a >= from && a <= to)
                entries.Add(new EshopPaymentEntry { OrderId = p.OrderId, Kind = "authorization", PayPalId = p.AuthorizationId, Amount = p.Amount, At = a });
            if (p.CaptureId is not null && p.CapturedAt is { } c && c >= from && c <= to)
                entries.Add(new EshopPaymentEntry { OrderId = p.OrderId, Kind = "capture", PayPalId = p.CaptureId, Amount = p.CapturedAmount ?? p.Amount, At = c });
        }
        foreach (var r in refunds.Where(r => r.CreatedAt >= from && r.CreatedAt <= to))
            entries.Add(new EshopPaymentEntry { OrderId = r.OrderId, Kind = "refund", PayPalId = r.PayPalRefundId, Amount = r.Amount, At = r.CreatedAt });
        report.EshopEntryCount = entries.Count;

        // every PayPal id eShop holds -> its order (not only those in range: a PayPal row may belong to an older order)
        var idToOrder = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in payments)
        {
            foreach (var id in new[] { p.PayPalOrderId, p.AuthorizationId, p.CaptureId })
                if (!string.IsNullOrEmpty(id)) idToOrder[id] = p.OrderId;
        }
        foreach (var r in refunds) idToOrder[r.PayPalRefundId] = r.OrderId;

        foreach (var t in transactions)
        {
            t.OrderId = OrderFor(t, idToOrder);
            (t.OrderId is null ? report.InPayPalNotInEshop : report.Matched).Add(t);
        }

        var seen = new HashSet<string>(
            transactions.SelectMany(t => new[] { t.TransactionId, t.ReferenceId }).Where(s => !string.IsNullOrEmpty(s))!,
            StringComparer.OrdinalIgnoreCase);
        report.InEshopNotInPayPal = entries.Where(e => !seen.Contains(e.PayPalId)).OrderBy(e => e.At).ToList();
        if (report.ReportingMayLag && report.InEshopNotInPayPal.Count > 0)
            report.Warnings.Add("The range ends within PayPal's reporting lag (up to ~3 hours): eShop entries missing from PayPal may simply not be reported yet.");
        return report;
    }

    /// <summary>A PayPal row belongs to an eShop order only when it carries a PayPal id eShop persisted for that order.</summary>
    private static int? OrderFor(PayPalTransactionView t, Dictionary<string, int> idToOrder)
    {
        foreach (var key in new[] { t.TransactionId, t.ReferenceId })
            if (!string.IsNullOrEmpty(key) && idToOrder.TryGetValue(key, out var o)) return o;
        return null;
    }

    /// <summary>RFC 3339 with seconds, as the search requires.</summary>
    private static string Iso(DateTimeOffset d) => d.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}

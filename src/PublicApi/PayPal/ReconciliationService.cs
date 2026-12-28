using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

/// <summary>Lines PayPal's transaction report up against eShop orders, over the whole range and all pages.</summary>
public class ReconciliationService
{
    private const int PageSize = 500;
    private const int MaxPagesTotal = 200;                       // backstop; hitting it sets Truncated
    private static readonly TimeSpan Window = TimeSpan.FromDays(31);   // PayPal's per-call maximum

    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;

    public ReconciliationService(CatalogContext db, PayPalGateway paypal)
    {
        _db = db; _paypal = paypal;
    }

    public async Task<ReconciliationReport> RunAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        if (to <= from) throw new PaymentException(400, "INVALID_RANGE", "'to' must be after 'from'.");
        from = from.ToUniversalTime(); to = to.ToUniversalTime();
        if (from.Second != 0 || from.Millisecond != 0) { }

        var report = new ReconciliationReport { From = from, To = to };
        var raw = new List<ReconciliationTransaction>();
        var pages = 0;

        for (var start = from; start < to && !report.Truncated; start += Window)
        {
            var end = start + Window < to ? start + Window : to;
            report.WindowsRead++;
            var page = 1;
            var totalPages = 1;
            while (page <= totalPages)
            {
                if (pages >= MaxPagesTotal)
                {
                    report.Truncated = true;
                    report.Warnings.Add($"Stopped after {MaxPagesTotal} pages; narrow the range for a complete report.");
                    break;
                }
                try
                {
                    var res = await _paypal.SearchTransactionsAsync(Fmt(start), Fmt(end), page, PageSize);
                    pages++;
                    report.PagesRead = pages;
                    totalPages = res.TotalPages ?? 1;
                    report.LedgerLastRefreshed = res.LastRefreshedDatetime ?? report.LedgerLastRefreshed;
                    foreach (var d in res.TransactionDetails ?? Array.Empty<PayPalServerSdk.Models.TransactionDetails>())
                    {
                        var t = d.TransactionInfo;
                        if (t == null) continue;
                        raw.Add(new ReconciliationTransaction
                        {
                            TransactionId = t.TransactionId,
                            PayPalReferenceId = t.PaypalReferenceId,
                            EventCode = t.TransactionEventCode,
                            Status = t.TransactionStatus,
                            Amount = PaymentHelpers.ParseMoney(t.TransactionAmount?.Value),
                            Currency = t.TransactionAmount?.CurrencyCode,
                            Fee = PaymentHelpers.ParseMoney(t.FeeAmount?.Value),
                            InitiatedAt = t.TransactionInitiationDate,
                            CustomField = t.CustomField
                        });
                    }
                    page++;
                }
                catch (PayPalFailure f)
                {
                    report.Truncated = true;
                    report.Warnings.Add($"PayPal window {Fmt(start)}..{Fmt(end)} page {page} failed" +
                        (f.Status.HasValue ? $" (HTTP {f.Status})" : "") + $": {f.Describe()} (debug_id {f.DebugId})");
                    break;
                }
            }
        }

        // eShop's side: every capture/refund id we hold, plus what we know about authorizations
        var payments = await _db.OrderPayments.AsNoTracking().Include(p => p.Refunds).Where(p => p.CaptureId != null).ToListAsync(ct);
        var byTxn = new Dictionary<string, (int OrderId, string Kind)>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in payments)
        {
            byTxn[p.CaptureId!] = (p.OrderId, "capture");
            foreach (var r in p.Refunds.Where(r => r.PayPalRefundId != null)) byTxn[r.PayPalRefundId!] = (p.OrderId, "refund");
        }

        foreach (var t in raw)
        {
            if (t.TransactionId != null && byTxn.TryGetValue(t.TransactionId, out var hit))
            { t.MatchedOrderId = hit.OrderId; t.MatchedOn = "transaction id (" + hit.Kind + ")"; }
            else if (t.PayPalReferenceId != null && byTxn.TryGetValue(t.PayPalReferenceId, out var hit2))
            { t.MatchedOrderId = hit2.OrderId; t.MatchedOn = "reference id (" + hit2.Kind + ")"; }
            else if (TryOrderFromCustomField(t.CustomField, out var oid) && payments.Any(p => p.OrderId == oid))
            { t.MatchedOrderId = oid; t.MatchedOn = "custom field"; }
        }

        report.PayPalTransactions = raw;
        report.UnmatchedPayPalTransactions = raw.Where(t => t.MatchedOrderId == null).ToList();
        report.MatchedCount = raw.Count - report.UnmatchedPayPalTransactions.Count;

        // eShop entries inside the range that PayPal's report does not list
        var seen = new HashSet<string>(raw.SelectMany(t => new[] { t.TransactionId, t.PayPalReferenceId }).Where(x => x != null)!, StringComparer.OrdinalIgnoreCase);
        foreach (var p in payments)
        {
            if (p.CapturedAt.HasValue && p.CapturedAt >= from && p.CapturedAt < to && !seen.Contains(p.CaptureId!))
                report.UnmatchedOrderEntries.Add(new ReconciliationOrderEntry
                { OrderId = p.OrderId, Kind = "capture", PayPalId = p.CaptureId, Amount = p.CapturedAmount ?? p.Amount, At = p.CapturedAt });
            foreach (var r in p.Refunds.Where(r => r.PayPalRefundId != null && r.CreatedAt >= from && r.CreatedAt < to && !seen.Contains(r.PayPalRefundId!)))
                report.UnmatchedOrderEntries.Add(new ReconciliationOrderEntry
                { OrderId = p.OrderId, Kind = "refund", PayPalId = r.PayPalRefundId, Amount = r.Amount, At = r.CreatedAt });
        }
        return report;
    }

    private static bool TryOrderFromCustomField(string? field, out int orderId)
    {
        orderId = 0;
        const string prefix = "esw-order-";
        if (field == null || !field.StartsWith(prefix, StringComparison.Ordinal)) return false;
        return int.TryParse(field[prefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out orderId);
    }

    /// <summary>RFC 3339 with seconds and an explicit offset, as PayPal requires.</summary>
    private static string Fmt(DateTimeOffset t) => t.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}

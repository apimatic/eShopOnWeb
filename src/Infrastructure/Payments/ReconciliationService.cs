using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public record ReconciledItem(string TransactionId, string Kind, int? OrderId, decimal? Amount, string? Currency, string? PaypalStatus, string? PaypalEventCode, string? InitiatedAt);
public record EshopOnlyItem(string Kind, int OrderId, string PaypalId, decimal Amount, string Currency, DateTimeOffset At);
public record ReconciliationReport(
    DateTimeOffset From, DateTimeOffset To, bool Complete, int PagesFetched, int PaypalTransactions, string? PaypalLastRefreshed,
    IReadOnlyList<ReconciledItem> Matched, IReadOnlyList<ReconciledItem> PaypalOnly, IReadOnlyList<EshopOnlyItem> EshopOnly);

/// <summary>Lines PayPal's own transaction record up against the captures and refunds eShop recorded.</summary>
public class ReconciliationService
{
    private static readonly TimeSpan MaxWindow = TimeSpan.FromDays(31);
    private const int MaxWindows = 12;
    private const int MaxPages = 1000;

    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;

    public ReconciliationService(CatalogContext db, PayPalGateway paypal)
    {
        _db = db; _paypal = paypal;
    }

    // Invoice ids this app sends look like "eshop-{orderId}-{nonce}"; custom ids are the bare order id.
    private static int? ParseOrderId(string? s)
    {
        if (s is null) return null;
        var parts = s.Split('-');
        return int.TryParse(parts.Length >= 2 && parts[0] == "eshop" ? parts[1] : s, out var id) ? id : null;
    }

    public async Task<ReconciliationReport> RunAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        if (to <= from) throw new PaymentException(400, "'to' must be after 'from'.");
        var windows = new List<(DateTimeOffset s, DateTimeOffset e)>();
        for (var s = from; s < to; s += MaxWindow) windows.Add((s, s + MaxWindow < to ? s + MaxWindow : to));
        if (windows.Count > MaxWindows) throw new PaymentException(400, $"The range may span at most {MaxWindows * 31} days.");

        var transactions = new Dictionary<string, TransactionRecord>();
        var complete = true;
        var pages = 0;
        string? refreshed = null;
        try
        {
            foreach (var (s, e) in windows)
            {
                var page = 1;
                var total = 1;
                do
                {
                    var p = await _paypal.SearchTransactionsPageAsync(s, e, page, ct);
                    pages++;
                    total = p.TotalPages;
                    refreshed = p.LastRefreshed ?? refreshed;
                    foreach (var t in p.Items) transactions[t.TransactionId] = t;
                    page++;
                    if (pages >= MaxPages && page <= total) { complete = false; break; }
                } while (page <= total);
                if (!complete) break;
            }
        }
        catch (PayPalCallException ex)
        {
            throw ex.ToPaymentException("PayPal's transaction search failed; no partial report is returned.");
        }

        var captures = await _db.OrderPayments.Where(p => p.CaptureId != null && p.CapturedAt >= from && p.CapturedAt <= to).ToListAsync(ct);
        var refunds = await _db.PaymentRefunds.Where(r => r.PaypalRefundId != null && r.CreatedAt >= from && r.CreatedAt <= to).ToListAsync(ct);
        var knownCaptures = await _db.OrderPayments.Where(p => p.CaptureId != null).Select(p => new { p.CaptureId, p.OrderId }).ToListAsync(ct);
        var knownRefunds = await _db.PaymentRefunds.Where(r => r.PaypalRefundId != null).Select(r => new { r.PaypalRefundId, r.OrderId }).ToListAsync(ct);
        var captureOrder = knownCaptures.ToDictionary(c => c.CaptureId!, c => c.OrderId);
        var refundOrder = knownRefunds.ToDictionary(r => r.PaypalRefundId!, r => r.OrderId);

        var matched = new List<ReconciledItem>();
        var paypalOnly = new List<ReconciledItem>();
        foreach (var t in transactions.Values.OrderBy(t => t.InitiatedAt))
        {
            if (captureOrder.TryGetValue(t.TransactionId, out var oc))
                matched.Add(new ReconciledItem(t.TransactionId, "capture", oc, t.Amount, t.Currency, t.Status, t.EventCode, t.InitiatedAt));
            else if (refundOrder.TryGetValue(t.TransactionId, out var orf))
                matched.Add(new ReconciledItem(t.TransactionId, "refund", orf, t.Amount, t.Currency, t.Status, t.EventCode, t.InitiatedAt));
            else if (ParseOrderId(t.InvoiceId ?? t.CustomField) is { } oid && await _db.Orders.AnyAsync(o => o.Id == oid, ct))
                paypalOnly.Add(new ReconciledItem(t.TransactionId, "unrecorded-for-order", oid, t.Amount, t.Currency, t.Status, t.EventCode, t.InitiatedAt));
            else
                paypalOnly.Add(new ReconciledItem(t.TransactionId, "unknown-to-eshop", null, t.Amount, t.Currency, t.Status, t.EventCode, t.InitiatedAt));
        }

        // eShop records PayPal does not show (reporting lags, or it never happened at PayPal).
        var eshopOnly = new List<EshopOnlyItem>();
        foreach (var c in captures.Where(c => !transactions.ContainsKey(c.CaptureId!)))
            eshopOnly.Add(new EshopOnlyItem("capture", c.OrderId, c.CaptureId!, c.CapturedAmount ?? c.ExpectedTotal, c.CurrencyCode, c.CapturedAt!.Value));
        foreach (var r in refunds.Where(r => !transactions.ContainsKey(r.PaypalRefundId!)))
            eshopOnly.Add(new EshopOnlyItem("refund", r.OrderId, r.PaypalRefundId!, r.Amount, r.CurrencyCode, r.CreatedAt));

        return new ReconciliationReport(from, to, complete, pages, transactions.Count, refreshed, matched, paypalOnly, eshopOnly);
    }
}

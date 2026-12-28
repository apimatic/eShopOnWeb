using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record ReconciliationEntry(string Kind, string? TransactionId, string? PayPalReference, int? OrderId, decimal? Amount, string? Currency, string? Status, string? Date, string Detail);
public record ReconciliationReport(DateTimeOffset From, DateTimeOffset To, bool Complete, int PagesFetched, string? PayPalLastRefreshed,
    int PayPalTransactionCount, List<ReconciliationEntry> Matched, List<ReconciliationEntry> PayPalOnly, List<ReconciliationEntry> EshopOnly);

public class ReconciliationService
{
    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;

    public ReconciliationService(CatalogContext db, PayPalGateway paypal) { _db = db; _paypal = paypal; }

    public async Task<ReconciliationReport> RunAsync(DateTimeOffset from, DateTimeOffset to)
    {
        if (to <= from) throw new PaymentRuleException(400, "'to' must be after 'from'.");
        if (to - from > TimeSpan.FromDays(366)) throw new PaymentRuleException(400, "The range may span at most 366 days.");

        var search = await _paypal.SearchTransactionsAsync(from, to);

        // eShop's records: every payment with a capture or refund that has an id PayPal should also know.
        var payments = await _db.OrderPayments.AsNoTracking().Where(p => p.CaptureId != null).ToListAsync();
        var byCapture = payments.ToDictionary(p => p.CaptureId!);
        var byRefund = payments.SelectMany(p => p.Refunds.Where(r => r.PayPalRefundId != null).Select(r => (Refund: r, Payment: p)))
            .GroupBy(x => x.Refund.PayPalRefundId!).ToDictionary(g => g.Key, g => g.First());
        var orderIdsByInvoice = payments.SelectMany(p => Enumerable.Range(1, p.AttemptNo).Select(a => (Invoice: _paypal.InvoiceId(p.OrderId, a), p.OrderId)))
            .GroupBy(x => x.Invoice).ToDictionary(g => g.Key, g => g.First().OrderId);

        var matched = new List<ReconciliationEntry>();
        var paypalOnly = new List<ReconciliationEntry>();
        var seen = new HashSet<string>();

        foreach (var row in search.Rows)
        {
            seen.Add(row.TransactionId);
            if (row.ReferenceId is not null) seen.Add(row.ReferenceId);
            int? orderId = null;
            string detail;
            if (byCapture.TryGetValue(row.TransactionId, out var cap)) { orderId = cap.OrderId; detail = "capture"; }
            else if (byRefund.TryGetValue(row.TransactionId, out var rf)) { orderId = rf.Payment.OrderId; detail = "refund"; }
            else if (row.ReferenceId is not null && byCapture.TryGetValue(row.ReferenceId, out var cap2)) { orderId = cap2.OrderId; detail = "related to capture"; }
            else if (row.InvoiceId is not null && orderIdsByInvoice.TryGetValue(row.InvoiceId, out var oid)) { orderId = oid; detail = "invoice id"; }
            else detail = "no eShop order";
            var entry = new ReconciliationEntry("paypal", row.TransactionId, row.ReferenceId, orderId, row.Amount, row.Currency, row.Status, row.Date, detail);
            (orderId is null ? paypalOnly : matched).Add(entry);
        }

        var eshopOnly = new List<ReconciliationEntry>();
        foreach (var p in payments)
        {
            if (p.CapturedAt is { } at && at >= from && at <= to && !seen.Contains(p.CaptureId!))
                eshopOnly.Add(new ReconciliationEntry("capture", p.CaptureId, null, p.OrderId, p.CapturedAmount, p.Currency, p.CaptureStatus, at.ToString("o"), "eShop recorded this capture; PayPal's search did not list it"));
            foreach (var r in p.Refunds)
                if (r.PayPalRefundId is not null && r.CreatedAt >= from && r.CreatedAt <= to && !seen.Contains(r.PayPalRefundId))
                    eshopOnly.Add(new ReconciliationEntry("refund", r.PayPalRefundId, p.CaptureId, p.OrderId, r.Amount, p.Currency, r.Status, r.CreatedAt.ToString("o"), "eShop recorded this refund; PayPal's search did not list it"));
        }

        return new ReconciliationReport(from, to, search.Complete, search.PagesFetched, search.LastRefreshed, search.Rows.Count, matched, paypalOnly, eshopOnly);
    }
}

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Lines PayPal's own transaction record up against eShop orders, over the whole requested range.</summary>
public class ReconciliationService
{
    // PayPal's transaction search accepts at most 31 days per call.
    private static readonly TimeSpan Window = TimeSpan.FromDays(30);
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(120);

    private readonly CatalogContext _db;
    private readonly IPayPalGateway _paypal;

    public ReconciliationService(CatalogContext db, IPayPalGateway paypal)
    {
        _db = db;
        _paypal = paypal;
    }

    public async Task<ReconciliationReport> ReportAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        if (to <= from) throw PaymentApiException.Invalid("'to' must be after 'from'.");
        var report = new ReconciliationReport { From = from, To = to };
        var rows = new List<TransactionRow>();
        var clock = Stopwatch.StartNew();

        for (var start = from; start < to; start += Window)
        {
            var end = start + Window < to ? start + Window : to;
            int page = 1, total = 1;
            do
            {
                if (clock.Elapsed > Budget)
                {
                    report.Complete = false;
                    report.TruncatedWindows.Add(new TruncatedWindow { Start = start, End = end, LastPageRead = page - 1, TotalPages = total });
                    break;
                }
                TransactionPageResult result;
                try { result = await _paypal.SearchTransactionsAsync(start, end, page, ct); }
                catch (PayPalGatewayException ex) { throw PaymentService.MapGateway(ex, 422, "search_refused", "PayPal's transaction search failed"); }
                rows.AddRange(result.Rows);
                total = result.TotalPages;
                page++;
            } while (page <= total);
        }
        report.PayPalTransactionCount = rows.Count;

        var payments = await _db.OrderPayments.Include(p => p.Refunds).AsNoTracking()
            .Where(p => p.PayPalOrderId != null || p.AuthorizationId != null).ToListAsync(ct);
        var ids = new Dictionary<string, OrderPayment>(StringComparer.Ordinal);
        foreach (var p in payments)
            foreach (var id in new[] { p.PayPalOrderId, p.AuthorizationId, p.CaptureId }.Concat(p.Refunds.Select(r => r.RefundId)))
                if (!string.IsNullOrEmpty(id)) ids[id] = p;
        var byKey = payments.ToDictionary(p => p.PaymentKey);

        var matchedOrders = new HashSet<int>();
        foreach (var row in rows)
        {
            var entry = new ReconciliationEntry
            {
                TransactionId = row.TransactionId, ReferenceId = row.ReferenceId, EventCode = row.EventCode, Status = row.Status,
                Amount = row.Amount, Currency = row.Currency, Date = row.Date
            };
            var payment = Find(row, ids, byKey);
            if (payment is null) { report.PayPalOnly.Add(entry); continue; }
            entry.OrderId = payment.OrderId;
            matchedOrders.Add(payment.OrderId);
            report.Matched.Add(entry);
        }

        // eShop side: payments with PayPal activity inside the range that PayPal's list does not show.
        bool InRange(DateTimeOffset? t) => t is { } v && v >= from && v <= to;
        foreach (var p in payments)
        {
            var active = InRange(p.AuthorizedAt) || InRange(p.CapturedAt) || p.Refunds.Any(r => InRange(r.CreatedAt));
            if (!active || matchedOrders.Contains(p.OrderId)) continue;
            report.EshopOnly.Add(new EshopOnlyEntry
            {
                OrderId = p.OrderId, Status = p.Status.ToString(), PayPalOrderId = p.PayPalOrderId,
                AuthorizationId = p.AuthorizationId, CaptureId = p.CaptureId,
                RefundIds = p.Refunds.Where(r => r.RefundId != null).Select(r => r.RefundId!).ToList()
            });
        }
        return report;
    }

    private static OrderPayment? Find(TransactionRow row, Dictionary<string, OrderPayment> ids, Dictionary<string, OrderPayment> byKey)
    {
        if (row.TransactionId is { } t && ids.TryGetValue(t, out var p1)) return p1;
        if (row.ReferenceId is { } r && ids.TryGetValue(r, out var p2)) return p2;
        // custom id is eshop-{paymentKey}; invoice id is ESHOP-{paymentKey}-{attempt}
        if (row.CustomField is { } cf && cf.StartsWith("eshop-", StringComparison.Ordinal) && byKey.TryGetValue(cf[6..], out var p3)) return p3;
        if (row.InvoiceId is { } inv && inv.StartsWith("ESHOP-", StringComparison.Ordinal))
        {
            var parts = inv.Split('-');
            if (parts.Length >= 2 && byKey.TryGetValue(parts[1], out var p4)) return p4;
        }
        return null;
    }
}

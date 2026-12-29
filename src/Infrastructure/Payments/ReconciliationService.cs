using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Data;
using PayPalServerSdk;
using PayPalServerSdk.Models;
using PayPalServerSdk.Requests.TransactionSearch;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public sealed record PayPalTransactionLine(string? TransactionId, string? ReferenceId, string? EventCode, string? Status,
    string? InitiatedAt, string? Amount, string? Currency, string? Fee, string? InvoiceId, int? EshopOrderId, string? Kind);
public sealed record EshopPaymentLine(int OrderId, string Kind, string PayPalId, decimal Amount, DateTimeOffset At);
public sealed record ReconciliationReport(
    DateTimeOffset From, DateTimeOffset To, bool Complete, int WindowsFetched, int PagesFetched, int PayPalTransactionCount,
    string? PayPalLastRefreshed, string? Note,
    IReadOnlyList<PayPalTransactionLine> Matched,
    IReadOnlyList<PayPalTransactionLine> PayPalOnly,
    IReadOnlyList<EshopPaymentLine> EshopOnly);

public class ReconciliationService
{
    private const int PageSize = 500;
    private const int MaxPagesPerWindow = 200; // safety ceiling; hitting it is reported via Complete = false

    private readonly CatalogContext _db;
    private readonly PayPalServerSdkClient _paypal;

    public ReconciliationService(CatalogContext db, PayPalServerSdkClient paypal) { _db = db; _paypal = paypal; }

    public async Task<ReconciliationReport> RunAsync(DateTimeOffset from, DateTimeOffset to)
    {
        if (to <= from) throw PaymentException.BadRequest("'to' must be after 'from'.");
        from = from.ToUniversalTime(); to = to.ToUniversalTime();

        var lines = new List<TransactionDetails>();
        var complete = true; var windows = 0; var pages = 0; string? refreshed = null;
        // Transaction search allows at most 31 days per call: walk the range in windows, and each window page by page.
        for (var start = from; start < to; start = start.AddDays(31))
        {
            var end = start.AddDays(31) < to ? start.AddDays(31) : to;
            windows++;
            var page = 1; var totalPages = 1;
            while (page <= totalPages)
            {
                if (page > MaxPagesPerWindow) { complete = false; break; }
                SearchResponse r;
                var pageNo = page;
                var s = start; var e = end;
                try
                {
                    r = await PayPalCall.RunRaw(() => _paypal.TransactionSearch.SearchTransactions(new SearchTransactionsRequest
                    {
                        StartDate = Iso(s), EndDate = Iso(e), Fields = "transaction_info",
                        BalanceAffectingRecordsOnly = "N", PageSize = PageSize, Page = pageNo,
                    }));
                }
                catch (PayPalRefusedException ex) { throw PayPalCall.ToPayment(ex, "search transactions"); }
                catch (PayPalUnknownOutcomeException ex) { throw new PaymentException(502, "paypal_unavailable", "PayPal did not answer the transaction search.", ex); }

                pages++;
                lines.AddRange(r.TransactionDetails ?? []);
                refreshed = r.LastRefreshedDatetime ?? refreshed;
                totalPages = r.TotalPages ?? 1;
                page++;
            }
        }

        var payments = await _db.OrderPayments.AsNoTracking().ToListAsync();
        var refunds = await _db.RefundRecords.AsNoTracking().ToListAsync();
        var byPayPalId = new Dictionary<string, (int OrderId, string Kind)>();
        foreach (var p in payments)
        {
            if (p.AuthorizationId is not null) byPayPalId[p.AuthorizationId] = (p.OrderId, "authorization");
            if (p.CaptureId is not null) byPayPalId[p.CaptureId] = (p.OrderId, "capture");
        }
        var byInvoice = payments.Where(p => p.InvoiceId is not null).ToDictionary(p => p.InvoiceId!, p => p.OrderId);
        foreach (var r in refunds.Where(r => r.PayPalRefundId is not null)) byPayPalId[r.PayPalRefundId!] = (r.OrderId, "refund");

        var matched = new List<PayPalTransactionLine>(); var paypalOnly = new List<PayPalTransactionLine>();
        var seen = new HashSet<string>();
        foreach (var d in lines)
        {
            var t = d.TransactionInfo; if (t is null) continue;
            int? orderId = null; string? kind = null;
            if (t.TransactionId is not null && byPayPalId.TryGetValue(t.TransactionId, out var k1)) (orderId, kind) = (k1.OrderId, k1.Kind);
            else if (t.PaypalReferenceId is not null && byPayPalId.TryGetValue(t.PaypalReferenceId, out var k2)) (orderId, kind) = (k2.OrderId, k2.Kind);
            else if (t.InvoiceId is { } inv && byInvoice.TryGetValue(inv, out var oid)) (orderId, kind) = (oid, "invoice");

            var line = new PayPalTransactionLine(t.TransactionId, t.PaypalReferenceId, t.TransactionEventCode, t.TransactionStatus,
                t.TransactionInitiationDate, t.TransactionAmount?.Value, t.TransactionAmount?.CurrencyCode, t.FeeAmount?.Value, t.InvoiceId, orderId, kind);
            if (orderId is null) paypalOnly.Add(line);
            else
            {
                matched.Add(line);
                if (t.TransactionId is not null) seen.Add(t.TransactionId);
                if (t.PaypalReferenceId is not null) seen.Add(t.PaypalReferenceId);
            }
        }

        // eShop payments (captures and refunds) in range that PayPal's search did not list.
        var eshopOnly = new List<EshopPaymentLine>();
        foreach (var p in payments.Where(p => p.CaptureId is not null && p.CapturedAt >= from && p.CapturedAt <= to && !seen.Contains(p.CaptureId!)))
            eshopOnly.Add(new EshopPaymentLine(p.OrderId, "capture", p.CaptureId!, p.CapturedAmount ?? p.Amount, p.CapturedAt!.Value));
        foreach (var r in refunds.Where(r => r.PayPalRefundId is not null && r.CreatedAt >= from && r.CreatedAt <= to && !seen.Contains(r.PayPalRefundId!)))
            eshopOnly.Add(new EshopPaymentLine(r.OrderId, "refund", r.PayPalRefundId!, r.Amount, r.CreatedAt));

        var note = "PayPal transaction reporting lags live activity; recent payments may appear as eshopOnly until PayPal's report catches up."
                   + (complete ? "" : " The page ceiling was reached: the PayPal side is incomplete.");
        return new ReconciliationReport(from, to, complete, windows, pages, lines.Count, refreshed, note, matched, paypalOnly, eshopOnly);
    }

    private static string Iso(DateTimeOffset d) => d.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}

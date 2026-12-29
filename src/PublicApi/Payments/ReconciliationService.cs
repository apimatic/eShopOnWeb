using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using PayPalServerSdk;
using PayPalServerSdk.Models;
using PayPalServerSdk.Requests.TransactionSearch;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class ReconciliationService
{
    private const int MaxWindowDays = 31;       // PayPal's per-call maximum
    private const int PageSize = 500;
    private const int MaxPagesTotal = 400;      // safety cap; hitting it is reported via `truncated`

    private readonly CatalogContext _db;
    private readonly PayPalServerSdkClient _client;
    private readonly PayPalCaller _paypal;

    public ReconciliationService(CatalogContext db, PayPalServerSdkClient client, PayPalCaller paypal)
    { _db = db; _client = client; _paypal = paypal; }

    public async Task<object> RunAsync(string? fromText, string? toText, CancellationToken ct)
    {
        if (!DateTimeOffset.TryParse(fromText, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var from)
            || !DateTimeOffset.TryParse(toText, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var to))
            throw new PaymentException(400, "'from' and 'to' must be ISO-8601 date-times.");
        from = from.ToUniversalTime(); to = to.ToUniversalTime();
        if (to <= from) throw new PaymentException(400, "'to' must be after 'from'.");

        var txns = new List<TransactionInformation>();
        var windows = new List<object>();
        var incomplete = new List<object>();
        var pagesTotal = 0;
        var truncated = false;

        for (var start = from; start < to; start = start.AddDays(MaxWindowDays))
        {
            var end = start.AddDays(MaxWindowDays) < to ? start.AddDays(MaxWindowDays) : to;
            var s = start.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
            var e = end.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
            var page = 1; int totalPages = 1; var fetched = 0; DateTimeOffset? refreshed = null;
            try
            {
                do
                {
                    if (pagesTotal >= MaxPagesTotal) { truncated = true; break; }
                    var p = page;
                    var resp = await _paypal.RunRaw("SearchTransactions", c => _client.TransactionSearch.SearchTransactions(new SearchTransactionsRequest
                    {
                        StartDate = s,
                        EndDate = e,
                        Page = p,
                        PageSize = PageSize,
                        BalanceAffectingRecordsOnly = "N"
                    }, cancellationToken: c));
                    pagesTotal++; fetched++;
                    totalPages = resp.TotalPages ?? 1;
                    foreach (var d in resp.TransactionDetails ?? new List<TransactionDetails>())
                        if (d.TransactionInfo != null) txns.Add(d.TransactionInfo);
                    page++;
                } while (page <= totalPages);
            }
            catch (PayPalCallException ex)
            {
                incomplete.Add(new { start = s, end = e, error = $"HTTP {ex.StatusInt}: {ex.Fault?.Message}" });
                truncated = true;
            }
            if (page <= totalPages) { truncated = true; incomplete.Add(new { start = s, end = e, pagesFetched = fetched, totalPages }); }
            windows.Add(new { start = s, end = e, pagesFetched = fetched, totalPages });
        }

        // eShop's side: payments with PayPal activity in the range.
        var payments = await _db.OrderPayments.Include(p => p.Refunds)
            .Where(p => p.AuthorizationId != null || p.CaptureId != null).ToListAsync(ct);
        bool InRange(DateTimeOffset? t) => t.HasValue && t.Value >= from && t.Value <= to;
        var local = payments.Where(p => InRange(p.AuthorizedAt) || InRange(p.CapturedAt) || p.Refunds.Any(r => InRange(r.CreatedAt))).ToList();

        var byPayPalId = new Dictionary<string, (int OrderId, string Kind)>();
        foreach (var p in payments)
        {
            if (p.AuthorizationId != null) byPayPalId[p.AuthorizationId] = (p.OrderId, "authorization");
            if (p.CaptureId != null) byPayPalId[p.CaptureId] = (p.OrderId, "capture");
            foreach (var r in p.Refunds) byPayPalId[r.PayPalRefundId] = (p.OrderId, "refund");
        }

        var matched = new List<object>(); var paypalOnly = new List<object>(); var seenLocal = new HashSet<string>();
        foreach (var t in txns)
        {
            int? orderId = null; string? kind = null;
            if (t.TransactionId != null && byPayPalId.TryGetValue(t.TransactionId, out var m)) { orderId = m.OrderId; kind = m.Kind; seenLocal.Add(t.TransactionId); }
            else if (t.PaypalReferenceId != null && byPayPalId.TryGetValue(t.PaypalReferenceId, out var m2)) { orderId = m2.OrderId; kind = m2.Kind; seenLocal.Add(t.PaypalReferenceId); }
            else if (t.InvoiceId != null && payments.FirstOrDefault(p => t.InvoiceId == $"ESHOP-{p.Ref}-{p.Attempt}") is { } byInvoice)
            { orderId = byInvoice.OrderId; kind = "invoice"; }

            var row = new
            {
                transactionId = t.TransactionId,
                referenceId = t.PaypalReferenceId,
                eventCode = t.TransactionEventCode,
                status = t.TransactionStatus,
                initiated = t.TransactionInitiationDate,
                amount = t.TransactionAmount?.Value,
                currency = t.TransactionAmount?.CurrencyCode,
                fee = t.FeeAmount?.Value,
                invoiceId = t.InvoiceId,
                orderId,
                matchedOn = kind
            };
            if (orderId.HasValue) matched.Add(row); else paypalOnly.Add(row);
        }

        var shopOnly = new List<object>();
        foreach (var p in local)
        {
            void Check(string? id, string kind, decimal? amount)
            {
                if (id != null && !seenLocal.Contains(id)) shopOnly.Add(new { orderId = p.OrderId, kind, payPalId = id, amount });
            }
            Check(p.AuthorizationId, "authorization", p.Amount);
            Check(p.CaptureId, "capture", p.CapturedAmount);
            foreach (var r in p.Refunds) Check(r.PayPalRefundId, "refund", r.Amount);
        }

        return new
        {
            from, to,
            paypalTransactionCount = txns.Count,
            matched,
            paypalOnly,
            eshopOnly = shopOnly,
            windows,
            truncated,
            incompleteWindows = incomplete,
            note = "PayPal transaction reporting lags live activity by up to ~3 hours; recent eshopOnly entries may simply not be reported yet."
        };
    }
}

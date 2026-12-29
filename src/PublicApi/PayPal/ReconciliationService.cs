using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using PayPalServerSdk;
using PayPalServerSdk.Models;
using PayPalServerSdk.Requests.TransactionSearch;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

public class ReconciledTransaction
{
    public string TransactionId { get; set; } = "";
    public int? OrderId { get; set; }
    public string Kind { get; set; } = "";
    public string? EventCode { get; set; }
    public string? Status { get; set; }
    public string? Currency { get; set; }
    public string? Amount { get; set; }
    public string? InvoiceId { get; set; }
    public string? InitiatedAt { get; set; }
}

public class EshopOnlyRecord
{
    public int OrderId { get; set; }
    public string Kind { get; set; } = "";
    public string PayPalId { get; set; } = "";
    public decimal Amount { get; set; }
    public DateTimeOffset At { get; set; }
}

public class ReconciliationReport
{
    public DateTimeOffset From { get; set; }
    public DateTimeOffset To { get; set; }
    /// <summary>False when the search stopped before reading everything (page ceiling reached).</summary>
    public bool Complete { get; set; }
    public int Windows { get; set; }
    public int PagesRead { get; set; }
    public int PayPalTransactionCount { get; set; }
    public string? PayPalLastRefreshed { get; set; }
    public List<ReconciledTransaction> Matched { get; set; } = new();
    /// <summary>PayPal knows the transaction, eShop has no order/payment for it.</summary>
    public List<ReconciledTransaction> PayPalOnly { get; set; } = new();
    /// <summary>eShop recorded a capture/refund in the range that PayPal's report does not show (reporting lags).</summary>
    public List<EshopOnlyRecord> EshopOnly { get; set; } = new();
}

public class ReconciliationService
{
    private const int MaxPages = 200;
    private static readonly TimeSpan WindowSize = TimeSpan.FromDays(30);   // PayPal allows at most 31 days per search
    private const int PageSize = 500;

    private readonly CatalogContext _db;
    private readonly PayPalServerSdkClient _paypal;
    private readonly PayPalCaller _caller;

    public ReconciliationService(CatalogContext db, PayPalServerSdkClient paypal, PayPalCaller caller)
    {
        _db = db; _paypal = paypal; _caller = caller;
    }

    public async Task<ReconciliationReport> RunAsync(DateTimeOffset from, DateTimeOffset to)
    {
        if (to <= from) throw new PaymentRuleException(HttpStatusCode.BadRequest, "'to' must be after 'from'.");
        using var budget = PayPalServiceCollectionExtensions.Budget();
        var ct = budget.Token;

        var report = new ReconciliationReport { From = from, To = to, Complete = true };
        var seen = new Dictionary<string, TransactionInformation>();

        // PayPal caps a search at 31 days and pages it: cover the whole range, every page.
        for (var start = from.ToUniversalTime(); start < to; start += WindowSize)
        {
            var end = start + WindowSize < to ? start + WindowSize : to.ToUniversalTime();
            report.Windows++;
            var page = 1;
            while (true)
            {
                if (report.PagesRead >= MaxPages) { report.Complete = false; break; }
                var current = page;
                var windowStart = start; var windowEnd = end;
                var resp = await _caller.Run("SearchTransactions", () => _paypal.TransactionSearch.SearchTransactions(
                    new SearchTransactionsRequest
                    {
                        StartDate = Iso(windowStart),
                        EndDate = Iso(windowEnd),
                        PageSize = PageSize,
                        Page = current
                    }, cancellationToken: ct));
                report.PagesRead++;
                report.PayPalLastRefreshed = resp.LastRefreshedDatetime ?? report.PayPalLastRefreshed;
                foreach (var t in resp.TransactionDetails ?? [])
                    if (t.TransactionInfo?.TransactionId is { } id) seen[id] = t.TransactionInfo;
                if (resp.TotalPages is not { } total || page >= total) break;
                page++;
            }
            if (!report.Complete) break;
        }
        report.PayPalTransactionCount = seen.Count;

        // eShop's side
        var payments = await _db.Payments.AsNoTracking().Include(p => p.Refunds)
            .Where(p => p.CaptureId != null).ToListAsync(ct);
        var byCapture = payments.ToDictionary(p => p.CaptureId!);
        var byRefund = payments.SelectMany(p => p.Refunds.Select(r => (r, p.OrderId)))
            .GroupBy(x => x.r.RefundId).ToDictionary(g => g.Key, g => g.First());

        var matchedIds = new HashSet<string>();
        foreach (var (id, info) in seen)
        {
            int? orderId = null; string kind = "other";
            if (byCapture.TryGetValue(id, out var cp)) { orderId = cp.OrderId; kind = "capture"; }
            else if (byRefund.TryGetValue(id, out var rf)) { orderId = rf.OrderId; kind = "refund"; }
            else if (info.PaypalReferenceId is { } rid && byCapture.TryGetValue(rid, out var cp2)) { orderId = cp2.OrderId; kind = "related"; }
            else if (info.InvoiceId is { } invc && payments.FirstOrDefault(p => invc.StartsWith(p.Reference, StringComparison.OrdinalIgnoreCase)) is { } ip) { orderId = ip.OrderId; kind = "invoice"; }

            var row = new ReconciledTransaction
            {
                TransactionId = id,
                OrderId = orderId,
                Kind = kind,
                EventCode = info.TransactionEventCode,
                Status = info.TransactionStatus,
                Currency = info.TransactionAmount?.CurrencyCode,
                Amount = info.TransactionAmount?.Value,
                InvoiceId = info.InvoiceId,
                InitiatedAt = info.TransactionInitiationDate
            };
            if (orderId is null) report.PayPalOnly.Add(row);
            else { report.Matched.Add(row); matchedIds.Add(id); }
        }

        var lo = from.ToUniversalTime(); var hi = to.ToUniversalTime();
        foreach (var p in payments)
        {
            if (p.CapturedAt is { } c && c >= lo && c <= hi && !seen.ContainsKey(p.CaptureId!))
                report.EshopOnly.Add(new EshopOnlyRecord { OrderId = p.OrderId, Kind = "capture", PayPalId = p.CaptureId!, Amount = p.CapturedAmount ?? p.Amount, At = c });
            foreach (var r in p.Refunds)
                if (r.CreatedAt >= lo && r.CreatedAt <= hi && !seen.ContainsKey(r.RefundId))
                    report.EshopOnly.Add(new EshopOnlyRecord { OrderId = p.OrderId, Kind = "refund", PayPalId = r.RefundId, Amount = r.Amount, At = r.CreatedAt });
        }
        return report;
    }


    private static string Iso(DateTimeOffset t) => t.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}

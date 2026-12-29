using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using PayPalServerSdk.Models;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record PayPalTransactionDto(string? TransactionId, string? ReferenceId, string? EventCode, string? Status, decimal? Amount, string? Currency, string? Date, string? InvoiceId, string? CustomField);
public record MatchedTransactionDto(PayPalTransactionDto Transaction, int OrderId, string Kind);
public record EShopOnlyDto(int OrderId, string Kind, string PayPalId, DateTimeOffset At, bool WithinPayPalReportingLag);
public record ReconciliationDto(DateTimeOffset From, DateTimeOffset To, int WindowsSearched, int PagesRead, int PayPalTransactionCount, bool Truncated,
    string Note, IReadOnlyList<MatchedTransactionDto> Matched, IReadOnlyList<PayPalTransactionDto> PayPalOnly, IReadOnlyList<EShopOnlyDto> EShopOnly);

/// <summary>Lines PayPal's own transaction record up against eShop's payments over a whole date range.</summary>
public class ReconciliationService
{
    private static readonly TimeSpan MaxWindow = TimeSpan.FromDays(31);
    private static readonly TimeSpan ReportingLag = TimeSpan.FromHours(3);
    private const int MaxWindows = 40;      // about 3.4 years: PayPal keeps 3 years of history
    private const int MaxPagesTotal = 400;  // 400 x 500 = 200k transactions; beyond it the result says Truncated

    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;

    public ReconciliationService(CatalogContext db, PayPalGateway paypal) { _db = db; _paypal = paypal; }

    public async Task<ReconciliationDto> RunAsync(DateTimeOffset from, DateTimeOffset to)
    {
        if (to <= from) throw new PaymentProblem(422, "invalid_range", "'to' must be after 'from'.");
        var windows = new List<(DateTimeOffset S, DateTimeOffset E)>();
        for (var s = from; s < to; s += MaxWindow)
            windows.Add((s, s + MaxWindow < to ? s + MaxWindow : to));
        if (windows.Count > MaxWindows)
            throw new PaymentProblem(422, "range_too_large", $"The range may span at most {MaxWindows * 31} days.");

        var txns = new List<PayPalTransactionDto>();
        var pages = 0;
        var truncated = false;
        foreach (var (s, e) in windows)
        {
            var page = 1;
            while (true)
            {
                if (pages >= MaxPagesTotal) { truncated = true; break; }
                var resp = await _paypal.SearchTransactionsAsync(s, e, page);
                pages++;
                foreach (var d in resp.TransactionDetails ?? Array.Empty<TransactionDetails>())
                {
                    var i = d.TransactionInfo;
                    if (i is null) continue;
                    txns.Add(new PayPalTransactionDto(i.TransactionId, i.PaypalReferenceId, i.TransactionEventCode, i.TransactionStatus,
                        PayPalGateway.Parse(i.TransactionAmount?.Value), i.TransactionAmount?.CurrencyCode,
                        i.TransactionInitiationDate, i.InvoiceId, i.CustomField));
                }
                if (page >= (resp.TotalPages ?? 1)) break;
                page++;
            }
            if (truncated) break;
        }

        var payments = await _db.Payments.AsNoTracking().Include(p => p.Refunds).ToListAsync();
        var known = new Dictionary<string, (int OrderId, string Kind)>();
        foreach (var p in payments)
        {
            Add(known, p.PayPalOrderId, p.OrderId, "order");
            Add(known, p.AuthorizationId, p.OrderId, "authorization");
            Add(known, p.CaptureId, p.OrderId, "capture");
            foreach (var r in p.Refunds) Add(known, r.PayPalRefundId, p.OrderId, "refund");
        }

        var matched = new List<MatchedTransactionDto>();
        var paypalOnly = new List<PayPalTransactionDto>();
        var seen = new HashSet<string>();
        foreach (var t in txns)
        {
            (int OrderId, string Kind) hit = default;
            var found = (t.TransactionId is not null && known.TryGetValue(t.TransactionId, out hit))
                        || (t.ReferenceId is not null && known.TryGetValue(t.ReferenceId, out hit));
            if (found)
            {
                matched.Add(new MatchedTransactionDto(t, hit.OrderId, hit.Kind));
                if (t.TransactionId is not null) seen.Add(t.TransactionId);
                if (t.ReferenceId is not null) seen.Add(t.ReferenceId);
            }
            else paypalOnly.Add(t);
        }

        // eShop-side activity inside the range that PayPal's list does not mention.
        var now = DateTimeOffset.UtcNow;
        var eshopOnly = new List<EShopOnlyDto>();
        void Check(int orderId, string kind, string? id, DateTimeOffset? at)
        {
            if (id is null || at is null || at < from || at >= to || seen.Contains(id)) return;
            eshopOnly.Add(new EShopOnlyDto(orderId, kind, id, at.Value, now - at.Value < ReportingLag));
        }
        foreach (var p in payments)
        {
            Check(p.OrderId, "authorization", p.AuthorizationId, p.AuthorizedAt);
            Check(p.OrderId, "capture", p.CaptureId, p.CapturedAt);
            foreach (var r in p.Refunds) Check(p.OrderId, "refund", r.PayPalRefundId, r.CreatedAt);
        }

        return new ReconciliationDto(from, to, windows.Count, pages, txns.Count, truncated,
            "PayPal's reporting can lag live activity by up to 3 hours; eShopOnly entries flagged withinPayPalReportingLag may simply not be reported yet.",
            matched, paypalOnly, eshopOnly);
    }

    private static void Add(Dictionary<string, (int, string)> map, string? id, int orderId, string kind)
    {
        if (!string.IsNullOrEmpty(id)) map[id] = (orderId, kind);
    }
}

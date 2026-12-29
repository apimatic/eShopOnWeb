using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Data;
using PayPalServerSdk;
using PayPalServerSdk.Models;
using PayPalServerSdk.Requests.TransactionSearch;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record PayPalTransactionView(
    string? TransactionId, string? ReferenceId, string? InvoiceId, string? CustomField, string? EventCode, string? Status,
    string? Currency, string? Amount, string? Fee, string? InitiatedAt, int? MatchedOrderId);

public record MissingAtPayPalView(int OrderId, string Kind, string PayPalId, decimal Amount, DateTimeOffset At);

public record ReconciliationReport(
    DateTimeOffset From,
    DateTimeOffset To,
    int Windows,
    int PagesRead,
    int TotalTransactions,
    bool Truncated,
    string? LastRefreshed,
    string Note,
    IReadOnlyList<PayPalTransactionView> Matched,
    IReadOnlyList<PayPalTransactionView> UnknownToEShop,
    IReadOnlyList<MissingAtPayPalView> UnknownToPayPal);

/// <summary>
/// Lists PayPal's own transaction record for a date range (every page of every 31-day window) and lines it up
/// against eShop payments.
/// </summary>
public class ReconciliationService
{
    private const int PageSize = 500;
    private const int MaxPages = 200;        // safety cap over the whole report; hitting it sets Truncated
    private static readonly TimeSpan MaxWindow = TimeSpan.FromDays(31);
    private static readonly Regex InvoicePattern = new(@"^eshop-(?<id>\d+)-(?<ts>\d+)(-\d+)?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly CatalogContext _db;
    private readonly PayPalServerSdkClient _paypal;
    private readonly PayPalCaller _call;

    public ReconciliationService(CatalogContext db, PayPalServerSdkClient paypal, PayPalCaller call)
    {
        _db = db; _paypal = paypal; _call = call;
    }

    private static string Stamp(DateTimeOffset t) => t.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    public async Task<ReconciliationReport> RunAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        if (to <= from) throw new PaymentException(400, "'to' must be later than 'from'.");

        var transactions = new List<TransactionInformation>();
        var pagesRead = 0;
        var windows = 0;
        var truncated = false;
        string? lastRefreshed = null;

        for (var start = from; start < to && !truncated; start += MaxWindow)
        {
            var end = start + MaxWindow < to ? start + MaxWindow : to;
            windows++;
            var page = 1;
            while (true)
            {
                if (pagesRead >= MaxPages) { truncated = true; break; }
                var current = page;
                var winStart = Stamp(start);
                var winEnd = Stamp(end);
                var response = await ReadPageAsync(winStart, winEnd, current, ct);
                pagesRead++;
                lastRefreshed = response.LastRefreshedDatetime ?? lastRefreshed;
                foreach (var d in response.TransactionDetails ?? Array.Empty<TransactionDetails>())
                    if (d.TransactionInfo != null) transactions.Add(d.TransactionInfo);

                var totalPages = response.TotalPages ?? 1;
                if (current >= totalPages || (response.TransactionDetails?.Count ?? 0) == 0) break;
                page++;
            }
        }

        var payments = await _db.Payments.Include(p => p.Refunds).ToListAsync(ct);
        var byPayPalId = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        void Index(string? id, int orderId) { if (!string.IsNullOrEmpty(id)) byPayPalId[id] = orderId; }
        foreach (var p in payments)
        {
            Index(p.PayPalOrderId, p.OrderId);
            Index(p.AuthorizationId, p.OrderId);
            Index(p.CaptureId, p.OrderId);
            foreach (var r in p.Refunds) Index(r.PayPalRefundId, p.OrderId);
        }

        var orderIds = payments.Select(p => p.OrderId).ToList();
        var stamps = (await _db.Orders.Where(o => orderIds.Contains(o.Id)).Select(o => new { o.Id, o.OrderDate }).ToListAsync(ct))
            .ToDictionary(o => o.Id, o => o.OrderDate.ToUnixTimeMilliseconds());

        var matched = new List<PayPalTransactionView>();
        var unknown = new List<PayPalTransactionView>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in transactions)
        {
            int? orderId = null;
            if (t.TransactionId != null && byPayPalId.TryGetValue(t.TransactionId, out var o1)) orderId = o1;
            else if (t.PaypalReferenceId != null && byPayPalId.TryGetValue(t.PaypalReferenceId, out var o2)) orderId = o2;
            else
            {
                foreach (var text in new[] { t.InvoiceId, t.CustomField })
                {
                    var m = text == null ? null : InvoicePattern.Match(text);
                    if (m is { Success: true } && int.TryParse(m.Groups["id"].Value, out var oid) && long.TryParse(m.Groups["ts"].Value, out var ts)
                        && stamps.TryGetValue(oid, out var known) && known == ts) { orderId = oid; break; } // reference is unique per order, not just per id
                }
            }

            if (t.TransactionId != null) seenIds.Add(t.TransactionId);
            var view = new PayPalTransactionView(
                t.TransactionId, t.PaypalReferenceId, t.InvoiceId, t.CustomField, t.TransactionEventCode, t.TransactionStatus,
                t.TransactionAmount?.CurrencyCode, t.TransactionAmount?.Value, t.FeeAmount?.Value, t.TransactionInitiationDate, orderId);
            (orderId.HasValue ? matched : unknown).Add(view);
        }

        // eShop captures and refunds inside the range that PayPal's record does not show
        var missing = new List<MissingAtPayPalView>();
        foreach (var p in payments)
        {
            if (p.CaptureId != null && p.CapturedAt is { } at && at >= from && at <= to && !seenIds.Contains(p.CaptureId))
                missing.Add(new MissingAtPayPalView(p.OrderId, "capture", p.CaptureId, p.CapturedAmount ?? 0, at));
            foreach (var r in p.Refunds)
                if (r.PayPalRefundId != null && r.CreatedAt >= from && r.CreatedAt <= to && !seenIds.Contains(r.PayPalRefundId))
                    missing.Add(new MissingAtPayPalView(p.OrderId, "refund", r.PayPalRefundId, r.Amount, r.CreatedAt));
        }

        return new ReconciliationReport(from, to, windows, pagesRead, transactions.Count, truncated, lastRefreshed,
            "PayPal transaction reporting can lag live activity by several hours: recent eShop payments may legitimately appear under UnknownToPayPal until PayPal's record catches up.",
            matched, unknown, missing);
    }

    private Task<SearchResponse> ReadPageAsync(string start, string end, int page, CancellationToken ct) =>
        _call.ReadAsync("SearchTransactions", c => _paypal.TransactionSearch.SearchTransactions(new SearchTransactionsRequest
        {
            StartDate = start,
            EndDate = end,
            Fields = "transaction_info",
            PageSize = PageSize,
            Page = page
        }, cancellationToken: c), ct);
}

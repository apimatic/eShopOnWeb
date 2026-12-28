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
using Sdk = PayPalServerSdk.Models;
using SearchReq = PayPalServerSdk.Requests.TransactionSearch;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record ReconTransaction(string? TransactionId, string? Status, string? EventCode, string? Amount, string? Currency, string? Fee,
    string? InvoiceId, string? ReferenceId, DateTimeOffset? Date, int? OrderId, string? MatchedOn);

public record ReconEshopEntry(int OrderId, string Kind, string? PayPalId, decimal Amount, string Currency, DateTimeOffset? At);

public record ReconWindow(DateTimeOffset Start, DateTimeOffset End, int Pages, int TotalItems, string? LastRefreshedDatetime);

public record ReconciliationReport(
    DateTimeOffset From, DateTimeOffset To,
    bool Complete, IReadOnlyList<string> Notes, IReadOnlyList<ReconWindow> Windows,
    IReadOnlyList<ReconTransaction> Matched, IReadOnlyList<ReconTransaction> PayPalOnly, IReadOnlyList<ReconEshopEntry> EshopOnly);

/// <summary>Lines PayPal's own transaction record up against eShop orders so unmatched items on either side are visible.</summary>
public class ReconciliationService
{
    // PayPal allows at most 31 days per search: walk the range in 30-day windows.
    private static readonly TimeSpan Window = TimeSpan.FromDays(30);
    private static readonly TimeSpan MaxSpan = TimeSpan.FromDays(3 * 365);
    private const int PageSize = 500;
    private const int MaxPagesPerWindow = 200;

    private readonly CatalogContext _db;
    private readonly PayPalServerSdkClient _client;
    private readonly PayPalRunner _paypal;

    public ReconciliationService(CatalogContext db, PayPalServerSdkClient client, PayPalRunner paypal)
    {
        _db = db; _client = client; _paypal = paypal;
    }

    public async Task<ReconciliationReport> RunAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        if (to <= from) throw new PaymentException(400, "'to' must be after 'from'.");
        if (to - from > MaxSpan) throw new PaymentException(400, "The range may span at most three years (PayPal's reporting horizon).");

        var notes = new List<string>();
        var complete = true;
        var windows = new List<ReconWindow>();
        var seen = new Dictionary<string, Sdk.TransactionInformation>();

        for (var start = from; start < to; start += Window)
        {
            var end = start + Window < to ? start + Window : to;
            var page = 1;
            var totalPages = 1;
            var items = 0;
            string? refreshed = null;
            while (page <= totalPages)
            {
                if (page > MaxPagesPerWindow)
                {
                    complete = false;
                    notes.Add($"Window {start:u}..{end:u} was cut short after {MaxPagesPerWindow} pages; narrow the range.");
                    break;
                }
                var p = page;
                var s = start; var e = end;
                // A failure on any page fails the report rather than silently returning a partial one.
                var resp = await _paypal.Read("SearchTransactions", t => _client.TransactionSearch.SearchTransactions(new SearchReq.SearchTransactionsRequest
                {
                    StartDate = Rfc3339(s),
                    EndDate = Rfc3339(e),
                    BalanceAffectingRecordsOnly = "N",
                    PageSize = PageSize,
                    Page = p
                }, cancellationToken: t), ct);
                totalPages = resp.TotalPages ?? 1;
                items = resp.TotalItems ?? items;
                refreshed = resp.LastRefreshedDatetime;
                foreach (var d in resp.TransactionDetails ?? Array.Empty<Sdk.TransactionDetails>())
                {
                    var info = d.TransactionInfo;
                    if (info?.TransactionId != null) seen[info.TransactionId] = info; // boundary instants can appear in two windows
                }
                page++;
            }
            windows.Add(new ReconWindow(start, end, Math.Min(page - 1, MaxPagesPerWindow), items, refreshed));
        }

        // eShop side
        var payments = await _db.Payments.AsNoTracking().ToListAsync(ct);
        var refunds = await _db.PaymentRefunds.AsNoTracking().ToListAsync(ct);
        var byTxn = new Dictionary<string, (int Order, string On)>();
        var byRef = new Dictionary<string, (int Order, string On)>();
        foreach (var p in payments)
        {
            if (p.CaptureId != null) byTxn[p.CaptureId] = (p.OrderId, "capture id");
            if (p.AuthorizationId != null) byTxn[p.AuthorizationId] = (p.OrderId, "authorization id");
            if (p.PayPalOrderId != null) byRef[p.PayPalOrderId] = (p.OrderId, "PayPal order id");
        }
        foreach (var r in refunds) if (r.PayPalRefundId != null) byTxn[r.PayPalRefundId] = (r.OrderId, "refund id");
        var orderIds = payments.Select(p => p.OrderId).ToHashSet();

        var matched = new List<ReconTransaction>();
        var payPalOnly = new List<ReconTransaction>();
        var matchedEshopIds = new HashSet<string>();
        foreach (var info in seen.Values.OrderBy(i => i.TransactionInitiationDate))
        {
            int? orderId = null; string? on = null;
            if (info.TransactionId != null && byTxn.TryGetValue(info.TransactionId, out var a)) { orderId = a.Order; on = a.On; }
            else if (RefOf(info) is { } inv && inv.StartsWith("ESHOP-", StringComparison.Ordinal) &&
                     int.TryParse(inv.Split('-')[1], NumberStyles.None, CultureInfo.InvariantCulture, out var n) && orderIds.Contains(n)) { orderId = n; on = "custom id"; }
            else if (info.PaypalReferenceId != null && (byRef.TryGetValue(info.PaypalReferenceId, out var b) || byTxn.TryGetValue(info.PaypalReferenceId, out b))) { orderId = b.Order; on = "reference id"; }

            var line = new ReconTransaction(info.TransactionId, info.TransactionStatus, info.TransactionEventCode,
                info.TransactionAmount?.Value, info.TransactionAmount?.CurrencyCode, info.FeeAmount?.Value,
                info.InvoiceId, info.PaypalReferenceId, ParseDate(info.TransactionInitiationDate), orderId, on);
            if (orderId.HasValue) { matched.Add(line); if (info.TransactionId != null) matchedEshopIds.Add(info.TransactionId); if (info.PaypalReferenceId != null) matchedEshopIds.Add(info.PaypalReferenceId); }
            else payPalOnly.Add(line);
        }

        // eShop records inside the range that PayPal's report does not (yet) show.
        var eshopOnly = new List<ReconEshopEntry>();
        foreach (var p in payments.Where(p => p.CaptureId != null && p.CapturedAt >= from && p.CapturedAt < to))
            if (!matchedEshopIds.Contains(p.CaptureId!))
                eshopOnly.Add(new ReconEshopEntry(p.OrderId, "capture", p.CaptureId, p.CapturedAmount ?? p.Amount, p.Currency, p.CapturedAt));
        foreach (var r in refunds.Where(r => r.PayPalRefundId != null && r.CreatedAt >= from && r.CreatedAt < to))
            if (!matchedEshopIds.Contains(r.PayPalRefundId!))
                eshopOnly.Add(new ReconEshopEntry(r.OrderId, "refund", r.PayPalRefundId, r.Amount, r.Currency, r.CreatedAt));

        if (eshopOnly.Count > 0)
            notes.Add("eshopOnly entries may simply be PayPal reporting lag (transactions can take up to 3 hours to appear); see each window's lastRefreshedDatetime.");

        return new ReconciliationReport(from, to, complete, notes, windows, matched, payPalOnly, eshopOnly);
    }

    // The merchant reference we sent as custom_id (PayPal reports it as custom_field) or invoice_id.
    private static string? RefOf(Sdk.TransactionInformation i) => i.CustomField ?? i.InvoiceId;

    private static string Rfc3339(DateTimeOffset d) => d.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static DateTimeOffset? ParseDate(string? s) =>
        s != null && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;
}

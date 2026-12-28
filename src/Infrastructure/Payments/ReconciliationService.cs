using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using PayPalServerSdk;
using PayPalServerSdk.Core.ErrorResponse;
using PayPalServerSdk.Core.Exceptions;
using PayPalServerSdk.Models;
using PayPalServerSdk.Requests.TransactionSearch;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

/// <summary>
/// Lines PayPal's transaction report up against eShop orders. The range is cut into windows of at
/// most 31 days and every page of every window is read.
/// </summary>
public class ReconciliationService : IReconciliationService
{
    private static readonly TimeSpan MaxWindow = TimeSpan.FromDays(31);
    private static readonly TimeSpan ReportingLag = TimeSpan.FromHours(3);
    private const int PageSize = 500;
    private const int MaxPagesPerWindow = 1000; // backstop against a provider that never ends

    private readonly CatalogContext _db;
    private readonly PayPalServerSdkClient _paypal;
    private readonly ILogger<ReconciliationService> _log;

    public ReconciliationService(CatalogContext db, PayPalServerSdkClient paypal, ILogger<ReconciliationService> log)
    {
        _db = db; _paypal = paypal; _log = log;
    }

    public async Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from, DateTimeOffset to)
    {
        from = from.ToUniversalTime();
        to = to.ToUniversalTime();
        if (from >= to)
            throw new PaymentException(400, "bad_range", "'from' must be earlier than 'to'.");

        var warnings = new List<string>();
        var complete = true;
        if (from < DateTimeOffset.UtcNow.AddYears(-3))
        {
            complete = false;
            warnings.Add("PayPal reporting only covers the last three years; the earlier part of the range is not reported.");
        }
        var now = DateTimeOffset.UtcNow;
        if (to > now) to = now;
        if (from >= to) throw new PaymentException(400, "bad_range", "The range lies entirely in the future.");

        var rows = new List<TransactionInformation>();
        string? refreshed = null;
        int windows = 0, pages = 0;
        for (var start = from; start < to; start = start.Add(MaxWindow))
        {
            var end = start.Add(MaxWindow) < to ? start.Add(MaxWindow) : to;
            windows++;
            var page = 1;
            while (true)
            {
                SearchResponse res;
                var s = start; var e = end; var p = page;
                try
                {
                    res = await _paypal.TransactionSearch.SearchTransactions(new SearchTransactionsRequest
                    {
                        StartDate = s.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                        EndDate = e.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                        Fields = "transaction_info",
                        BalanceAffectingRecordsOnly = "N",
                        PageSize = PageSize,
                        Page = p
                    });
                }
                catch (Exception ex) when (ex is ApiException or SdkConnectionException)
                {
                    var status = ex is ApiException a ? (int)a.StatusCode : 0;
                    _log.LogWarning("Reconciliation: window {Start}..{End} page {Page} failed (HTTP {Status})", s, e, p, status);
                    warnings.Add($"Window {s:u}..{e:u} page {p} could not be read from PayPal (HTTP {status}); the report is incomplete.");
                    complete = false;
                    break;
                }
                pages++;
                refreshed = res.LastRefreshedDatetime ?? refreshed;
                rows.AddRange((res.TransactionDetails ?? Array.Empty<TransactionDetails>()).Select(d => d.TransactionInfo).Where(i => i is not null)!);
                var total = res.TotalPages ?? 1;
                if (page >= total) break;
                if (++page > MaxPagesPerWindow)
                {
                    complete = false;
                    warnings.Add($"Window {start:u}..{end:u} exceeded {MaxPagesPerWindow} pages and was cut short.");
                    break;
                }
            }
        }

        // eShop side: payments with PayPal activity in the range.
        var payments = await _db.OrderPayments.Include(p => p.Refunds).ToListAsync();
        bool InRange(DateTimeOffset? t) => t is { } v && v >= from && v <= to;
        var relevant = payments.Where(p => InRange(p.AuthorizedAt) || InRange(p.CapturedAt) || p.Refunds.Any(r => InRange(r.CreatedAt))).ToList();

        var idToOrder = new Dictionary<string, int>();
        void Map(string? id, int orderId) { if (!string.IsNullOrEmpty(id)) idToOrder[id] = orderId; }
        foreach (var p in payments)
        {
            Map(p.AuthorizationId, p.OrderId); Map(p.CaptureId, p.OrderId); Map(p.PayPalOrderId, p.OrderId);
            foreach (var r in p.Refunds) Map(r.RefundId, p.OrderId);
        }

        int? OrderFor(TransactionInformation t)
        {
            foreach (var id in new[] { t.TransactionId, t.PaypalReferenceId })
                if (id is not null && idToOrder.TryGetValue(id, out var o)) return o;
            // invoice ids we sent look like eshop-pay-{order}-{n} / eshop-capture-{order}-{n}
            var parts = t.InvoiceId?.Split('-');
            if (parts is { Length: 4 } && parts[0] == "eshop" && parts[1] is "pay" or "capture" && int.TryParse(parts[2], out var oid)
                && payments.Any(p => p.OrderId == oid)) return oid;
            return null;
        }

        var matched = new List<ReconciliationEntry>();
        var unmatched = new List<ReconciliationEntry>();
        var seenOrders = new HashSet<int>();
        var seenIds = new HashSet<string>();
        foreach (var t in rows)
        {
            var oid = OrderFor(t);
            var entry = ToEntry(t, oid, oid is null ? "In PayPal's record but no eShop order carries it." : null);
            if (oid is null) unmatched.Add(entry);
            else { matched.Add(entry); seenOrders.Add(oid.Value); }
            if (t.TransactionId is not null) seenIds.Add(t.TransactionId);
            if (t.PaypalReferenceId is not null) seenIds.Add(t.PaypalReferenceId);
        }

        var missing = new List<ReconciliationEntry>();
        var pending = new List<ReconciliationEntry>();
        foreach (var p in relevant.Where(p => !seenOrders.Contains(p.OrderId)))
        {
            var latest = new[] { p.AuthorizedAt, p.CapturedAt }.Concat(p.Refunds.Select(r => (DateTimeOffset?)r.CreatedAt)).Max();
            var entry = new ReconciliationEntry("eshop-order", p.CaptureId ?? p.AuthorizationId, p.PayPalOrderId, null,
                p.CaptureStatus ?? p.AuthorizationStatus, null, p.CapturedAmount ?? p.AuthorizedAmount, p.Currency, latest, p.OrderId, null);
            if (latest is { } l && now - l < ReportingLag)
                pending.Add(entry with { Note = "Within PayPal's reporting lag (about 3 hours); not yet expected in the report." });
            else
                missing.Add(entry with { Note = "eShop recorded PayPal activity but PayPal's report has no matching transaction." });
        }

        return new ReconciliationReport(from, to, complete, windows, pages, rows.Count, refreshed, warnings,
            matched, unmatched, missing, pending);
    }

    private static ReconciliationEntry ToEntry(TransactionInformation t, int? orderId, string? note) => new(
        "paypal-transaction", t.TransactionId, t.PaypalReferenceId, t.InvoiceId, t.TransactionStatus, t.TransactionEventCode,
        ParseAmt(t.TransactionAmount), t.TransactionAmount?.CurrencyCode,
        DateTimeOffset.TryParse(t.TransactionInitiationDate, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null,
        orderId, note);

    private static decimal? ParseAmt(MoneyTransactionSearch? m) =>
        decimal.TryParse(m?.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var v) ? v : null;
}

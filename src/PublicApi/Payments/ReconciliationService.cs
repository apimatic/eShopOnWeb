using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using PayPalServerSdk.Models;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record ReconcileWindow(string Start, string End, int PagesFetched, int? TotalPages, int? TotalItems, int ItemsFetched, bool Truncated, string? Error);
public record PayPalTransactionView(string? TransactionId, string? ReferenceId, string? EventCode, string? Status, decimal? Amount, string? Currency,
    string? Date, int? OrderId, string Match, string? Note);
public record EshopOnlyView(int OrderId, string Kind, string? PayPalId, decimal? Amount, DateTimeOffset? At, string Note);
public record ReconciliationReport(DateTimeOffset From, DateTimeOffset To, DateTimeOffset EffectiveFrom, DateTimeOffset EffectiveTo, bool Complete,
    int WindowCount, List<ReconcileWindow> Windows, int PayPalTransactionCount, int MatchedCount,
    List<PayPalTransactionView> Matched, List<PayPalTransactionView> PayPalOnly, List<EshopOnlyView> EshopOnly, List<string> Warnings);

/// <summary>Lines PayPal's own transaction record up against eShop payments, both ways, over a whole date range.</summary>
public class ReconciliationService
{
    private const int WindowDays = 30;            // PayPal allows 31 days per search
    private const int PageSize = 500;             // PayPal's maximum
    private const int MaxPagesPerWindow = 200;    // our own backstop against a provider that never ends
    private const int MaxWindows = 40;            // ~3 years of history
    private static readonly TimeSpan ReportingLag = TimeSpan.FromHours(3);

    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly TimeProvider _clock;
    private readonly ILogger<ReconciliationService> _log;

    public ReconciliationService(CatalogContext db, PayPalGateway paypal, TimeProvider clock, ILogger<ReconciliationService> log)
    {
        _db = db; _paypal = paypal; _clock = clock; _log = log;
    }

    private static string Fmt(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    public async Task<ReconciliationReport> Run(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        if (to <= from) throw new PaymentException(400, "invalid_range", "'from' must be earlier than 'to'.");
        var warnings = new List<string>();
        var now = _clock.GetUtcNow();
        var effFrom = from.ToUniversalTime();
        var effTo = to.ToUniversalTime();
        if (effTo > now) { effTo = now; warnings.Add("'to' is in the future and was clamped to now."); }
        var earliest = now.AddYears(-3).AddDays(1);
        if (effFrom < earliest) { effFrom = earliest; warnings.Add("PayPal only reports the previous three years; 'from' was clamped."); }
        if (effTo <= effFrom) throw new PaymentException(400, "invalid_range", "The range holds no searchable time.");

        var windows = new List<(DateTimeOffset S, DateTimeOffset E)>();
        for (var s = effFrom; s < effTo;)
        {
            var e = s.AddDays(WindowDays);
            if (e > effTo) e = effTo;
            windows.Add((s, e));
            s = e;
        }
        if (windows.Count > MaxWindows)
            throw new PaymentException(400, "range_too_large", $"The range needs {windows.Count} PayPal searches; the maximum is {MaxWindows} (about three years).");

        var views = new List<ReconcileWindow>();
        var seen = new Dictionary<string, TransactionDetails>();
        var complete = true;
        foreach (var (s, e) in windows)
        {
            ct.ThrowIfCancellationRequested();
            var (view, txs) = await ReadWindow(s, e, ct);
            views.Add(view);
            if (view.Error is not null || view.Truncated) complete = false;
            foreach (var t in txs)
            {
                var i = t.TransactionInfo;
                var key = $"{i?.TransactionId}|{i?.TransactionEventCode}|{i?.TransactionStatus}";
                seen.TryAdd(key, t);
            }
            if (view.TotalItems is { } ti && ti != view.ItemsFetched && view.Error is null)
                warnings.Add($"Window {view.Start}..{view.End}: PayPal reported {ti} items but {view.ItemsFetched} were read.");
        }
        if (!complete) warnings.Add("The report is INCOMPLETE: at least one window failed or hit the page cap (see windows[]).");
        if (effTo > now - ReportingLag)
            warnings.Add("PayPal's reporting lags live activity by up to three hours; very recent payments may not appear yet.");

        // ---- eShop side
        var payments = await _db.Payments.ToListAsync(ct);
        var byId = new Dictionary<string, (Payment P, string Kind, decimal? Amount)>();
        foreach (var p in payments)
        {
            if (p.CaptureId is not null) byId[p.CaptureId] = (p, "capture", p.CapturedAmount);
            foreach (var r in p.Refunds.Where(r => r.RefundId is not null)) byId[r.RefundId!] = (p, "refund", -r.Amount);
            if (p.AuthorizationId is not null) byId.TryAdd(p.AuthorizationId, (p, "authorization", p.Amount));
        }

        var matched = new List<PayPalTransactionView>();
        var paypalOnly = new List<PayPalTransactionView>();
        var seenIds = new HashSet<string>();
        foreach (var t in seen.Values)
        {
            var i = t.TransactionInfo;
            if (i?.TransactionId is null) continue;
            seenIds.Add(i.TransactionId);
            var amount = PayPalGateway.Parse(i.TransactionAmount);
            string? date = i.TransactionInitiationDate;
            if (byId.TryGetValue(i.TransactionId, out var hit))
            {
                var note = hit.Amount is { } ea && amount is { } pa && ea != pa ? $"amount differs: PayPal {pa}, eShop {ea}" : null;
                matched.Add(new(i.TransactionId, i.PaypalReferenceId, i.TransactionEventCode, i.TransactionStatus, amount, i.TransactionAmount?.CurrencyCode, date, hit.P.OrderId, hit.Kind, note));
            }
            else
            {
                int? orderId = null; string? note = "unknown to eShop";
                if (i.PaypalReferenceId is not null && byId.TryGetValue(i.PaypalReferenceId, out var rel))
                { orderId = rel.P.OrderId; note = $"references eShop order {orderId} but this transaction id is not recorded by eShop"; }
                else if (i.CustomField is { } cf && cf.StartsWith("eshop-order-", StringComparison.Ordinal) && int.TryParse(cf["eshop-order-".Length..], out var oid))
                { orderId = oid; note = $"tagged for eShop order {oid} but not recorded by eShop"; }
                paypalOnly.Add(new(i.TransactionId, i.PaypalReferenceId, i.TransactionEventCode, i.TransactionStatus, amount, i.TransactionAmount?.CurrencyCode, date, orderId, "paypal-only", note));
            }
        }

        var eshopOnly = new List<EshopOnlyView>();
        string Lag(DateTimeOffset at) => at > now - ReportingLag ? "not in PayPal's report; within the reporting lag, may still appear" : "not found in PayPal's transactions for this range";
        foreach (var p in payments)
        {
            if (p.CaptureId is not null && p.CapturedAt is { } ca && ca >= effFrom && ca <= effTo && !seenIds.Contains(p.CaptureId))
                eshopOnly.Add(new(p.OrderId, "capture", p.CaptureId, p.CapturedAmount, ca, Lag(ca) + (complete ? "" : " (report incomplete)")));
            foreach (var r in p.Refunds.Where(r => r.RefundId is not null && r.CreatedAt >= effFrom && r.CreatedAt <= effTo && !seenIds.Contains(r.RefundId!)))
                eshopOnly.Add(new(p.OrderId, "refund", r.RefundId, -r.Amount, r.CreatedAt, Lag(r.CreatedAt) + (complete ? "" : " (report incomplete)")));
        }

        _log.LogInformation("Reconciliation {From}..{To}: {Count} PayPal transactions, {Matched} matched, {PayPalOnly} PayPal-only, {EshopOnly} eShop-only, complete={Complete}",
            effFrom, effTo, seen.Count, matched.Count, paypalOnly.Count, eshopOnly.Count, complete);
        return new ReconciliationReport(from, to, effFrom, effTo, complete, windows.Count, views, seen.Count, matched.Count, matched, paypalOnly, eshopOnly, warnings);
    }

    private async Task<(ReconcileWindow, List<TransactionDetails>)> ReadWindow(DateTimeOffset s, DateTimeOffset e, CancellationToken ct)
    {
        var items = new List<TransactionDetails>();
        int pages = 0; int? totalPages = null, totalItems = null; string? error = null; var truncated = false;
        try
        {
            for (var page = 1; ; page++)
            {
                if (page > MaxPagesPerWindow) { truncated = true; break; }
                var r = await _paypal.SearchTransactions(Fmt(s), Fmt(e), page, PageSize, ct);
                pages++;
                totalPages = r.TotalPages ?? totalPages;
                totalItems = r.TotalItems ?? totalItems;
                var batch = r.TransactionDetails ?? [];
                items.AddRange(batch);
                if (batch.Count == 0 || page >= (r.TotalPages ?? 1)) break;
            }
        }
        catch (PayPalException ex)
        {
            error = ex.Message;
            _log.LogWarning("Reconciliation window {Start}..{End} failed: {Message}", Fmt(s), Fmt(e), ex.Message);
        }
        return (new ReconcileWindow(Fmt(s), Fmt(e), pages, totalPages, totalItems, items.Count, truncated, error), items);
    }
}

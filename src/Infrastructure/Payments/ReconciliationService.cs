using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using PayPalServerSdk.Models;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

/// <summary>
/// PayPal's own transaction record for a date range lined up against eShop's captures and refunds.
/// PayPal limits one search to 31 days, so the range is split into windows and every page of every window is walked.
/// </summary>
public class ReconciliationService
{
    public const int WindowDays = 30;
    public const int MaxRangeDays = 366;
    public const int MaxPagesPerWindow = 200;
    private static readonly TimeSpan Budget = TimeSpan.FromMinutes(3);

    private readonly CatalogContext _db;
    private readonly PayPalApi _api;
    private readonly TimeProvider _clock;
    private readonly ILogger<ReconciliationService> _log;

    public ReconciliationService(CatalogContext db, PayPalApi api, ILogger<ReconciliationService> log, TimeProvider? clock = null)
    {
        _db = db; _api = api; _log = log; _clock = clock ?? TimeProvider.System;
    }

    public async Task<ReconciliationReport> ReportAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken requestAborted)
    {
        from = from.ToUniversalTime(); to = to.ToUniversalTime();
        if (to <= from) throw new PaymentException(PaymentErrorKind.BadRequest, "'to' must be after 'from'.");
        if (to - from > TimeSpan.FromDays(MaxRangeDays)) throw new PaymentException(PaymentErrorKind.BadRequest, $"The range may span at most {MaxRangeDays} days.");
        var now = _clock.GetUtcNow();
        var effectiveTo = to > now ? now : to;
        if (effectiveTo <= from)
            return new ReconciliationReport(from, to, true, Array.Empty<ReconciliationWindow>(), 0, 0, 0,
                Array.Empty<ReconciliationLine>(), Array.Empty<ReconciliationLine>(), Array.Empty<ReconciliationLine>(), "The range lies in the future.");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        var ct = cts.Token;

        var rows = new Dictionary<string, TransactionInformation>();
        var truncated = new List<ReconciliationWindow>();
        var windows = 0;
        for (var start = from; start < effectiveTo; start = start.AddDays(WindowDays))
        {
            var end = start.AddDays(WindowDays) < effectiveTo ? start.AddDays(WindowDays) : effectiveTo;
            windows++;
            var page = 1;
            while (true)
            {
                SearchResponse r;
                try { r = await _api.SearchTransactions(Fmt(start), Fmt(end), page, ct); }
                catch (PayPalCallException ex) { throw PaymentErrors.From(ex); }
                foreach (var d in r.TransactionDetails ?? Array.Empty<TransactionDetails>())
                    if (d.TransactionInfo?.TransactionId is { } id) rows[id] = d.TransactionInfo;   // de-duplicates window edges
                var total = r.TotalPages ?? 1;
                if (page >= total) break;
                if (page >= MaxPagesPerWindow) { truncated.Add(new ReconciliationWindow(start, end)); break; }
                page++;
            }
        }

        // eShop's side: captures and refunds inside the range
        var payments = await _db.OrderPayments.AsNoTracking()
            .Where(p => p.CaptureId != null && p.CapturedAt >= from && p.CapturedAt <= to).ToListAsync(ct);
        var refunds = await _db.PaymentRefunds.AsNoTracking().Where(r => r.CreatedAt >= from && r.CreatedAt <= to).ToListAsync(ct);
        var captureById = payments.ToDictionary(p => p.CaptureId!, p => p);
        var refundById = refunds.GroupBy(r => r.PayPalRefundId).ToDictionary(g => g.Key, g => g.First());
        // also eShop captures/refunds outside the range but that PayPal returned inside it
        var knownCaptures = await _db.OrderPayments.AsNoTracking().Where(p => p.CaptureId != null && rows.Keys.Contains(p.CaptureId!)).ToListAsync(ct);
        foreach (var p in knownCaptures) captureById.TryAdd(p.CaptureId!, p);
        var knownRefunds = await _db.PaymentRefunds.AsNoTracking().Where(r => rows.Keys.Contains(r.PayPalRefundId)).ToListAsync(ct);
        foreach (var r in knownRefunds) refundById.TryAdd(r.PayPalRefundId, r);

        var matched = new List<ReconciliationLine>();
        var paypalOnly = new List<ReconciliationLine>();
        var usedCaptures = new HashSet<string>();
        var usedRefunds = new HashSet<string>();

        foreach (var t in rows.Values.OrderBy(t => t.TransactionInitiationDate))
        {
            int? orderId = null; string? how = null;
            if (t.TransactionId is { } id && captureById.TryGetValue(id, out var cp))
            { orderId = cp.OrderId; how = "capture"; usedCaptures.Add(id); }
            else if (t.TransactionId is { } rid && refundById.TryGetValue(rid, out var rf))
            { orderId = rf.OrderId; how = "refund"; usedRefunds.Add(rid); }
            else if (t.TransactionEventCode?.StartsWith("T11", StringComparison.Ordinal) == true && t.PaypalReferenceId is { } refCapture
                     && captureById.TryGetValue(refCapture, out var owner))
            {
                var amt = Math.Abs(PayPalMoney.Parse(t.TransactionAmount?.Value) ?? 0m);
                var candidate = refunds.Concat(knownRefunds).FirstOrDefault(x => x.OrderId == owner.OrderId && !usedRefunds.Contains(x.PayPalRefundId) && x.Amount == amt);
                if (candidate is not null) { orderId = owner.OrderId; how = "refund"; usedRefunds.Add(candidate.PayPalRefundId); }
            }
            var line = new ReconciliationLine(orderId is null ? "PayPalOnly" : "Matched", t.TransactionId, t.PaypalReferenceId, t.TransactionEventCode,
                t.TransactionStatus, t.TransactionInitiationDate, PayPalMoney.Parse(t.TransactionAmount?.Value), t.TransactionAmount?.CurrencyCode,
                PayPalMoney.Parse(t.FeeAmount?.Value), orderId, how);
            (orderId is null ? paypalOnly : matched).Add(line);
        }

        var eshopOnly = new List<ReconciliationLine>();
        foreach (var p in payments.Where(p => !usedCaptures.Contains(p.CaptureId!)))
            eshopOnly.Add(new ReconciliationLine("EShopOnly", p.CaptureId, null, null, p.CaptureStatus, p.CapturedAt?.ToString("O"), p.CapturedAmount, p.Currency, p.PayPalFee, p.OrderId, "capture"));
        foreach (var r in refunds.Where(r => !usedRefunds.Contains(r.PayPalRefundId)))
            eshopOnly.Add(new ReconciliationLine("EShopOnly", r.PayPalRefundId, null, null, r.Status, r.CreatedAt.ToString("O"), r.Amount, r.Currency, null, r.OrderId, "refund"));

        _log.LogInformation("Reconciliation {From}..{To}: {Rows} PayPal rows, {Matched} matched, {PayPalOnly} PayPal-only, {EShopOnly} eShop-only, truncated windows {Truncated}",
            from, to, rows.Count, matched.Count, paypalOnly.Count, eshopOnly.Count, truncated.Count);
        return new ReconciliationReport(from, to, truncated.Count == 0, truncated, windows, rows.Count, matched.Count, matched, paypalOnly, eshopOnly,
            "PayPal's transaction reporting lags live activity (up to a few hours): recent payments may legitimately appear as eShopOnly, and an empty range is a valid answer."
            + (effectiveTo < to ? " The end of the range was clamped to the current time." : ""));
    }

    private static string Fmt(DateTimeOffset d) => d.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}

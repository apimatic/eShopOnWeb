using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record ReconciliationLine(string Match, string? PayPalTransactionId, string? EventCode, string? PayPalStatus,
    decimal? PayPalAmount, string? Currency, decimal? PayPalFee, DateTimeOffset? PayPalDate,
    int? OrderId, string? LocalKind, string? LocalId, decimal? LocalAmount, DateTimeOffset? LocalDate, string? Note);

public record ReconciliationReport(DateTimeOffset From, DateTimeOffset To, bool Complete, string? IncompleteReason,
    int WindowsSearched, int PagesFetched, int PayPalTransactionCount, int Matched, int PayPalOnly, int EShopOnly,
    DateTimeOffset? CoveredUntil, IReadOnlyList<ReconciliationLine> Lines);

/// <summary>Lines up PayPal's transaction search with eShop's own payment records for a date range.</summary>
public class ReconciliationService
{
    private static readonly TimeSpan Window = TimeSpan.FromDays(30);      // PayPal allows at most 31 days per search
    private static readonly TimeSpan History = TimeSpan.FromDays(3 * 365 - 5); // PayPal lists the previous three years
    private static readonly TimeSpan ReportingLag = TimeSpan.FromHours(3);   // executed transactions take up to 3h to appear
    private const int MaxWindows = 36;
    private const int MaxPages = 400;

    private readonly CatalogContext _db;
    private readonly PayPalGateway _gateway;
    private readonly TimeProvider _time;
    private readonly ILogger<ReconciliationService> _logger;

    public ReconciliationService(CatalogContext db, PayPalGateway gateway, ILogger<ReconciliationService> logger, TimeProvider? time = null)
    {
        _db = db;
        _gateway = gateway;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>ISO-8601 date-time; a value without an offset is read as UTC.</summary>
    public static bool TryParseTimestamp(string? value, out DateTimeOffset result) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out result);

    public async Task<ReconciliationReport> RunAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        from = TrimSeconds(from);
        to = TrimSeconds(to);
        var now = _time.GetUtcNow();
        if (to <= from) throw new PaymentException(400, "invalid_range", "'from' must be earlier than 'to'.");
        if (from < now - History) throw new PaymentException(400, "range_too_old", "PayPal reporting only covers the previous three years.");

        // ---- PayPal's side: every window, every page.
        var rows = new Dictionary<string, PayPalTransaction>();
        var windows = 0;
        var pages = 0;
        string? incomplete = null;
        DateTimeOffset? covered = null;
        // PayPal rejects a search that ends in the future; nothing can exist after "now" anyway.
        var searchTo = to < now ? to : TrimSeconds(now);
        for (var start = from; start < searchTo; start += Window)
        {
            if (windows >= MaxWindows) { incomplete = $"Range exceeds {MaxWindows} search windows; narrow it."; break; }
            var end = start + Window < searchTo ? start + Window : searchTo;
            windows++;
            var page = 1;
            var totalPages = 1;
            try
            {
                do
                {
                    if (pages >= MaxPages) { incomplete = $"Stopped after {MaxPages} result pages; narrow the range."; break; }
                    var result = await _gateway.SearchTransactionsAsync(start, end, page, ct);
                    pages++;
                    totalPages = result.TotalPages;
                    foreach (var t in result.Transactions)
                        rows.TryAdd($"{t.TransactionId}|{t.EventCode}|{t.ReferenceId}", t);
                    page++;
                } while (page <= totalPages);
            }
            catch (PaymentException ex)
            {
                _logger.LogWarning("Reconciliation: window {Start}..{End} page {Page} failed: {Code} debug_id={DebugId}", start, end, page, ex.Code, ex.DebugId);
                incomplete = $"PayPal search failed for {start:u}..{end:u} (page {page}): {ex.Message}";
                break;
            }
            if (incomplete != null) break;
            covered = end;
        }

        // ---- eShop's side: captures and refunds recorded in the range.
        if (incomplete == null) covered = to; // everything up to 'to' is covered (nothing exists beyond now)
        var effectiveTo = covered ?? from;
        var payments = await _db.Payments.AsNoTracking().Include(p => p.Refunds)
            .Where(p => p.CaptureId != null).ToListAsync(ct);
        var local = new List<(string Kind, string Id, int OrderId, decimal Amount, DateTimeOffset Date)>();
        foreach (var p in payments)
        {
            if (p.CapturedAt is { } c && c >= from && c < to)
                local.Add(("capture", p.CaptureId!, p.OrderId, p.CapturedAmount ?? p.Amount, c));
            foreach (var r in p.Refunds.Where(r => r.RefundId != null && r.CreatedAt >= from && r.CreatedAt < to))
                local.Add(("refund", r.RefundId!, p.OrderId, r.Amount, r.CreatedAt));
        }
        var allLocalIds = payments.SelectMany(p => new[] { (p.CaptureId!, "capture", p.OrderId) }
            .Concat(p.Refunds.Where(r => r.RefundId != null).Select(r => (r.RefundId!, "refund", p.OrderId)))).ToLookup(x => x.Item1);
        var orderIdsWithCapture = payments.Select(p => p.OrderId).ToHashSet();

        var lines = new List<ReconciliationLine>();
        var seenLocal = new HashSet<string>();
        foreach (var t in rows.Values.OrderBy(t => t.Date))
        {
            (string Id, string Kind, int OrderId)? hit = null;
            foreach (var key in new[] { t.TransactionId, t.ReferenceId })
                if (key != null && allLocalIds[key].Any()) { var h = allLocalIds[key].First(); hit = (h.Item1, h.Item2, h.Item3); break; }
            int? refOrder = ParseOrderRef(t.CustomField, payments) ?? ParseOrderRef(t.InvoiceId, payments);
            if (hit != null)
            {
                seenLocal.Add(hit.Value.Id);
                var loc = local.FirstOrDefault(l => l.Id == hit.Value.Id);
                lines.Add(new ReconciliationLine("matched", t.TransactionId, t.EventCode, t.Status, t.Amount, t.Currency, t.Fee, t.Date,
                    hit.Value.OrderId, hit.Value.Kind, hit.Value.Id, loc.Id == null ? null : loc.Amount, loc.Id == null ? null : loc.Date, null));
            }
            else if (refOrder is { } o && orderIdsWithCapture.Contains(o))
            {
                var pay = payments.First(p => p.OrderId == o);
                seenLocal.Add(pay.CaptureId!);
                lines.Add(new ReconciliationLine("matched", t.TransactionId, t.EventCode, t.Status, t.Amount, t.Currency, t.Fee, t.Date,
                    o, "capture", pay.CaptureId, pay.CapturedAmount, pay.CapturedAt, "Matched by the order reference PayPal carries, not by transaction id."));
            }
            else
            {
                lines.Add(new ReconciliationLine("paypal_only", t.TransactionId, t.EventCode, t.Status, t.Amount, t.Currency, t.Fee, t.Date,
                    refOrder, null, null, null, null, "PayPal has this transaction; eShop has no matching payment record."));
            }
        }

        foreach (var l in local.Where(l => l.Date <= effectiveTo || covered == null).OrderBy(l => l.Date))
        {
            if (seenLocal.Contains(l.Id)) continue;
            var lagging = l.Date > now - ReportingLag;
            lines.Add(new ReconciliationLine("eshop_only", null, null, null, null, null, null, null, l.OrderId, l.Kind, l.Id, l.Amount, l.Date,
                lagging ? "Recorded within the last 3 hours; PayPal reporting may simply not show it yet."
                        : "eShop recorded this payment but PayPal's transaction search has no matching transaction."));
        }

        return new ReconciliationReport(from, to, incomplete == null, incomplete, windows, pages, rows.Count,
            lines.Count(x => x.Match == "matched"), lines.Count(x => x.Match == "paypal_only"), lines.Count(x => x.Match == "eshop_only"), covered, lines);
    }

    private static DateTimeOffset TrimSeconds(DateTimeOffset d) => new(d.UtcDateTime.Ticks - d.UtcDateTime.Ticks % TimeSpan.TicksPerSecond, TimeSpan.Zero);

    /// <summary>Order reference PayPal carries back: "eshop-order-{orderId}-{salt}"; the salt ties it to THIS database.</summary>
    private static int? ParseOrderRef(string? s, IEnumerable<Payment> payments)
    {
        if (s == null) return null;
        var m = Regex.Match(s, @"eshop-order-(\d+)-([0-9a-f]{32})");
        if (!m.Success) return null;
        var id = int.Parse(m.Groups[1].Value);
        return payments.Any(p => p.OrderId == id && p.KeySalt == m.Groups[2].Value) ? id : null;
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using PayPalServerSdk.Models;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record PayPalTransactionView(string? TransactionId, string? ReferenceId, string? EventCode, string? Status,
    string? InitiatedAt, decimal? Amount, string? Currency, decimal? Fee, string? InvoiceId, string? CustomField,
    int? MatchedOrderId, string? MatchedOn);

public record EShopOnlyView(int OrderId, string Kind, string PayPalId, DateTimeOffset At, decimal Amount);

public record ReconciliationReport(DateTimeOffset From, DateTimeOffset To, bool Complete, int Windows, int PagesRead, int PayPalTransactionCount,
    int MatchedCount, IReadOnlyList<PayPalTransactionView> Matched, IReadOnlyList<PayPalTransactionView> InPayPalNotInEShop,
    IReadOnlyList<EShopOnlyView> InEShopNotInPayPal, string Note);

/// <summary>
/// Lists PayPal's transaction record for a range (every window, every page) and lines it up with eShop payments.
/// </summary>
public class ReconciliationService
{
    // PayPal's search accepts at most 31 days per call; windows are kept just under that.
    private static readonly TimeSpan Window = TimeSpan.FromDays(30);
    private const int MaxPagesPerWindow = 500;

    private readonly PayPalGateway _paypal;
    private readonly CatalogContext _db;

    public ReconciliationService(PayPalGateway paypal, CatalogContext db)
    {
        _paypal = paypal;
        _db = db;
    }

    public static bool TryParseInstant(string? s, out DateTimeOffset value)
    {
        // A literal '+' in a query string arrives as a space; restore it.
        var t = s?.Trim().Replace(' ', '+');
        return DateTimeOffset.TryParse(t, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out value);
    }

    public async Task<ReconciliationReport> BuildAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        from = TruncateToSecond(from.ToUniversalTime());
        to = TruncateToSecond(to.ToUniversalTime());
        if (to <= from) throw new PaymentException(HttpStatusCode.BadRequest, "'to' must be after 'from'.");
        if (to - from > TimeSpan.FromDays(366)) throw new PaymentException(HttpStatusCode.BadRequest, "The range may not exceed 366 days.");

        var rows = new List<TransactionInformation>();
        var windows = 0;
        var pages = 0;
        var complete = true;
        for (var start = from; start < to; start += Window)
        {
            var end = start + Window < to ? start + Window : to;
            windows++;
            var page = 1;
            while (true)
            {
                var res = await _paypal.SearchTransactionsAsync(start, end, page, ct);
                pages++;
                rows.AddRange(res.TransactionDetails?.Select(d => d.TransactionInfo).Where(i => i is not null).Select(i => i!) ?? []);
                var totalPages = res.TotalPages ?? 1;
                if (page >= totalPages) break;
                if (page >= MaxPagesPerWindow) { complete = false; break; }
                page++;
            }
        }
        // Windows are half-open in effect but PayPal treats both ends as inclusive: drop duplicates across a boundary.
        rows = rows.GroupBy(r => r.TransactionId ?? Guid.NewGuid().ToString()).Select(g => g.First()).ToList();

        var payments = await _db.OrderPayments.ToListAsync(ct);
        var refunds = await _db.OrderRefunds.ToListAsync(ct);
        var byId = new Dictionary<string, (int OrderId, string Kind)>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in payments)
        {
            if (p.CaptureId is not null) byId[p.CaptureId] = (p.OrderId, "capture");
            if (p.AuthorizationId is not null) byId.TryAdd(p.AuthorizationId, (p.OrderId, "authorization"));
        }
        foreach (var r in refunds) byId[r.PayPalRefundId] = (r.OrderId, "refund");
        // The invoice tag put on a capture is unique to the payment (order id + PayPal order id), so a tag from another
        // deployment sharing the PayPal account never matches by accident.
        var byTag = payments.Where(p => p.PayPalOrderId is not null)
            .ToDictionary(p => $"{PaymentService.CustomRef(p.OrderId)}-{p.PayPalOrderId}", p => p.OrderId, StringComparer.OrdinalIgnoreCase);

        var matched = new List<PayPalTransactionView>();
        var paypalOnly = new List<PayPalTransactionView>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in rows)
        {
            var (orderId, via) = Match(t, byId, byTag);
            var view = new PayPalTransactionView(t.TransactionId, t.PaypalReferenceId, t.TransactionEventCode, t.TransactionStatus,
                t.TransactionInitiationDate, Money(t.TransactionAmount), t.TransactionAmount?.CurrencyCode, Money(t.FeeAmount),
                t.InvoiceId, t.CustomField, orderId, via);
            if (orderId is null) paypalOnly.Add(view);
            else matched.Add(view);
            if (t.TransactionId is not null) seenIds.Add(t.TransactionId);
            if (t.PaypalReferenceId is not null) seenIds.Add(t.PaypalReferenceId);
        }

        var eshopOnly = new List<EShopOnlyView>();
        foreach (var p in payments.Where(p => p.CaptureId is not null && p.CapturedAt is { } at && at >= from && at <= to && !seenIds.Contains(p.CaptureId!)))
            eshopOnly.Add(new EShopOnlyView(p.OrderId, "capture", p.CaptureId!, p.CapturedAt!.Value, p.CapturedAmount ?? p.Amount));
        foreach (var r in refunds.Where(r => r.CreatedAt >= from && r.CreatedAt <= to && !seenIds.Contains(r.PayPalRefundId)))
            eshopOnly.Add(new EShopOnlyView(r.OrderId, "refund", r.PayPalRefundId, r.CreatedAt, r.Amount));

        var note = complete
            ? "PayPal transaction reporting can lag live activity by up to a few hours; a very recent eShop payment may appear under inEShopNotInPayPal until it is reported."
            : "The page limit was reached for at least one window: the PayPal list is INCOMPLETE. Narrow the range.";
        return new ReconciliationReport(from, to, complete, windows, pages, rows.Count, matched.Count, matched, paypalOnly, eshopOnly, note);
    }

    private static (int? OrderId, string? Via) Match(TransactionInformation t, Dictionary<string, (int OrderId, string Kind)> byId, Dictionary<string, int> byTag)
    {
        foreach (var id in new[] { t.TransactionId, t.PaypalReferenceId })
            if (id is not null && byId.TryGetValue(id, out var hit)) return (hit.OrderId, $"{hit.Kind}-id");
        foreach (var tag in new[] { t.InvoiceId, t.CustomField })
            if (tag is not null && byTag.TryGetValue(tag, out var order)) return (order, "order-reference");
        return (null, null);
    }

    private static decimal? Money(MoneyTransactionSearch? m) =>
        m is not null && decimal.TryParse(m.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;

    private static DateTimeOffset TruncateToSecond(DateTimeOffset d) => new(d.Ticks - d.Ticks % TimeSpan.TicksPerSecond, d.Offset);
}

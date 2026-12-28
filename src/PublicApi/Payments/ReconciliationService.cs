using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Lines up PayPal's own transaction record for a date range against eShop's orders, both ways.</summary>
public class ReconciliationService
{
    // PayPal limits one search to 31 days and 500 rows a page.
    private static readonly TimeSpan Window = TimeSpan.FromDays(30);
    private const int PageSize = 500;
    private const int MaxPagesPerWindow = 200;
    private const int MaxWindows = 40;

    private readonly CatalogContext _db;
    private readonly IPayPalGateway _paypal;

    public ReconciliationService(CatalogContext db, IPayPalGateway paypal)
    {
        _db = db;
        _paypal = paypal;
    }

    public async Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        if (from >= to) throw new PaymentException(400, "invalid_range", "'from' must be before 'to'.");
        from = Trunc(from);
        to = Trunc(to);
        if ((to - from).TotalDays > Window.TotalDays * MaxWindows)
            throw new PaymentException(400, "range_too_large", $"The range may span at most {(int)(Window.TotalDays * MaxWindows)} days.");

        // 1. Everything PayPal reports for the range: every window, every page.
        var seen = new Dictionary<string, PayPalTransaction>();
        var anonymous = new List<PayPalTransaction>();
        var complete = true;
        var pages = 0;
        for (var start = from; start < to; start += Window)
        {
            var end = start + Window < to ? start + Window : to;
            var page = 1;
            var totalPages = 1;
            while (page <= totalPages)
            {
                if (page > MaxPagesPerWindow) { complete = false; break; }   // surfaced in the report, never silent
                var result = await _paypal.SearchTransactionsAsync(start, end, page, PageSize, ct);
                pages++;
                totalPages = Math.Max(result.TotalPages, 1);
                foreach (var t in result.Transactions)
                {
                    if (t.TransactionId is null) anonymous.Add(t);
                    else seen[t.TransactionId] = t;
                }
                page++;
            }
        }
        var transactions = seen.Values.Concat(anonymous).ToList();

        // 2. eShop's side.
        var payments = await _db.OrderPayments.AsNoTracking().Where(p => p.PayPalOrderId != null).ToListAsync(ct);
        var refunds = await _db.PaymentRefunds.AsNoTracking().ToListAsync(ct);
        var byKey = new Dictionary<string, (OrderPayment Payment, string Via)>(StringComparer.OrdinalIgnoreCase);
        void Index(string? id, OrderPayment p, string via) { if (!string.IsNullOrEmpty(id)) byKey.TryAdd(id, (p, via)); }
        var paymentById = payments.ToDictionary(p => p.OrderId);
        foreach (var p in payments)
        {
            Index(p.CaptureId, p, "capture");
            Index(p.AuthorizationId, p, "authorization");
            Index(p.PayPalOrderId, p, "paypalOrder");
            Index(p.InvoiceId, p, "invoice");
        }
        foreach (var r in refunds)
            if (paymentById.TryGetValue(r.OrderId, out var p)) Index(r.RefundId, p, "refund");

        // 3. Match both ways.
        var matched = new List<ReconciledTransaction>();
        var paypalOnly = new List<ReconciledTransaction>();
        var touched = new HashSet<int>();
        foreach (var t in transactions)
        {
            (OrderPayment Payment, string Via)? hit = null;
            foreach (var candidate in new[] { t.TransactionId, t.ReferenceId, t.InvoiceId })
                if (!string.IsNullOrEmpty(candidate) && byKey.TryGetValue(candidate, out var m)) { hit = m; break; }

            if (hit is { } h)
            {
                touched.Add(h.Payment.OrderId);
                bool? amountOk = h.Via == "capture" && t.Amount is { } amt && h.Payment.CapturedAmount is { } cap ? Math.Abs(amt) == cap : null;
                matched.Add(ToRow(t, h.Payment.OrderId, h.Payment.State, h.Via, amountOk));
            }
            else paypalOnly.Add(ToRow(t, null, null, null, null));
        }

        // 4. eShop payments with activity in the range that PayPal's record does not show.
        var eshopOnly = payments
            .Select(p => (Payment: p, At: p.CapturedAt ?? p.AuthorizedAt ?? p.CreatedAt))
            .Where(x => x.At >= from && x.At <= to && !touched.Contains(x.Payment.OrderId))
            .Select(x => new UnmatchedOrder(x.Payment.OrderId, x.Payment.State, x.Payment.PayPalOrderId, x.Payment.AuthorizationId, x.Payment.CaptureId, x.At))
            .ToList();

        var note = "PayPal's transaction reporting can lag live activity by up to a few hours; recent payments may appear under eShopOnly until PayPal reports them.";
        return new ReconciliationReport(from, to, complete, transactions.Count, pages, matched, paypalOnly, eshopOnly, note);
    }

    private static DateTimeOffset Trunc(DateTimeOffset d) =>
        new(d.UtcDateTime.Ticks - d.UtcDateTime.Ticks % TimeSpan.TicksPerSecond, TimeSpan.Zero);

    private static ReconciledTransaction ToRow(PayPalTransaction t, int? orderId, string? state, string? via, bool? amountOk) =>
        new(t.TransactionId, t.EventCode, t.Status, t.Amount, t.Currency, t.Fee, t.InitiatedAt, orderId, state, via, amountOk);
}

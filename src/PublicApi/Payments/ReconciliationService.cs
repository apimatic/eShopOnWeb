using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record ReconciledItem(string TransactionId, string Kind, int OrderId, decimal Amount, string Currency, DateTimeOffset? Date);
public record PayPalOnlyItem(string TransactionId, string? EventCode, decimal Amount, string? Currency, string? Status, string? CustomField, int? OrderHint, DateTimeOffset? Date);
public record ShopOnlyItem(int OrderId, string Kind, string PayPalId, decimal Amount, DateTimeOffset? At);
public record AmountMismatchItem(string TransactionId, string Kind, int OrderId, decimal PayPalAmount, decimal ShopAmount);

public class ReconciliationReport
{
    public DateTimeOffset From { get; set; }
    public DateTimeOffset To { get; set; }
    /// <summary>False when a safety ceiling stopped the read: the lists below are then partial.</summary>
    public bool Complete { get; set; }
    public int WindowsRead { get; set; }
    public int PagesRead { get; set; }
    public int PayPalTransactionsRead { get; set; }
    public string? PayPalLastRefreshed { get; set; }
    /// <summary>PayPal's reporting lags live activity by up to ~3 hours: an empty or short answer for a recent range is legitimate.</summary>
    public bool LagPossible { get; set; }
    public List<ReconciledItem> Matched { get; set; } = new();
    public List<PayPalOnlyItem> PayPalOnly { get; set; } = new();
    public List<ShopOnlyItem> ShopOnly { get; set; } = new();
    public List<AmountMismatchItem> AmountMismatch { get; set; } = new();
    public List<int> AuthorizedNotYetCaptured { get; set; } = new();
}

public class ReconciliationService
{
    private const int WindowDays = 31;           // PayPal's maximum range per search
    private const int MaxWindows = 24;           // ~2 years per report
    private const int MaxPagesPerWindow = 200;   // 100k transactions per window

    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;

    public ReconciliationService(CatalogContext db, PayPalGateway paypal)
    {
        _db = db;
        _paypal = paypal;
    }

    public async Task<ReconciliationReport> Reconcile(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        if (to <= from)
            throw new PaymentException(400, "'to' must be after 'from'.", "INVALID_RANGE");
        if ((to - from).TotalDays > WindowDays * MaxWindows)
            throw new PaymentException(400, $"The range may span at most {WindowDays * MaxWindows} days.", "INVALID_RANGE");

        var report = new ReconciliationReport { From = from, To = to, Complete = true };
        var all = new Dictionary<string, PayPalTransaction>();

        // Whole range, not the first page: <=31-day windows, every page of each.
        for (var start = from; start < to; start = start.AddDays(WindowDays))
        {
            var end = start.AddDays(WindowDays) < to ? start.AddDays(WindowDays) : to;
            report.WindowsRead++;
            var page = 1;
            while (true)
            {
                var result = await _paypal.SearchTransactions(start, end, page, ct);
                report.PagesRead++;
                report.PayPalLastRefreshed = result.LastRefreshed ?? report.PayPalLastRefreshed;
                foreach (var t in result.Transactions) all[t.Id] = t;
                if (page >= result.TotalPages) break;
                if (page >= MaxPagesPerWindow) { report.Complete = false; break; }
                page++;
            }
        }
        report.PayPalTransactionsRead = all.Count;
        report.LagPossible = to > DateTimeOffset.UtcNow.AddHours(-3);

        // Only payment (T00xx) and refund (T11xx) events are what eShop orders map to.
        var relevant = all.Values.Where(t => t.EventCode is { } e && (e.StartsWith("T00") || e.StartsWith("T11"))).ToList();
        var ids = relevant.Select(t => t.Id).ToList();

        var byCapture = await _db.OrderPayments.AsNoTracking().Where(p => p.CaptureId != null && ids.Contains(p.CaptureId)).ToListAsync(ct);
        var captureMap = byCapture.ToDictionary(p => p.CaptureId!);
        var refunds = await _db.OrderRefunds.AsNoTracking().Where(r => ids.Contains(r.PayPalRefundId)).ToListAsync(ct);
        var refundMap = refunds.ToDictionary(r => r.PayPalRefundId);
        var refundPayments = await _db.OrderPayments.AsNoTracking().Where(p => refunds.Select(r => r.OrderPaymentId).Contains(p.Id)).ToDictionaryAsync(p => p.Id, ct);

        foreach (var t in relevant)
        {
            var amount = Math.Abs(t.Amount);
            var currency = t.Currency ?? _paypal.Currency;
            if (captureMap.TryGetValue(t.Id, out var cp))
            {
                if (amount == (cp.CapturedAmount ?? 0m))
                    report.Matched.Add(new ReconciledItem(t.Id, "capture", cp.OrderId, amount, currency, t.Date));
                else
                    report.AmountMismatch.Add(new AmountMismatchItem(t.Id, "capture", cp.OrderId, amount, cp.CapturedAmount ?? 0m));
            }
            else if (refundMap.TryGetValue(t.Id, out var rf))
            {
                var orderId = refundPayments.TryGetValue(rf.OrderPaymentId, out var rp) ? rp.OrderId : 0;
                if (amount == rf.Amount)
                    report.Matched.Add(new ReconciledItem(t.Id, "refund", orderId, amount, currency, t.Date));
                else
                    report.AmountMismatch.Add(new AmountMismatchItem(t.Id, "refund", orderId, amount, rf.Amount));
            }
            else
            {
                report.PayPalOnly.Add(new PayPalOnlyItem(t.Id, t.EventCode, t.Amount, t.Currency, t.Status, t.CustomField, ParseOrderHint(t.CustomField), t.Date));
            }
        }

        // The reverse direction: captures/refunds eShop recorded in the range that PayPal's list doesn't have.
        if (report.Complete)
        {
            var seen = all.Keys.ToHashSet();
            var captured = await _db.OrderPayments.AsNoTracking()
                .Where(p => p.CaptureId != null && p.CapturedAt >= from && p.CapturedAt <= to).ToListAsync(ct);
            foreach (var p in captured.Where(p => !seen.Contains(p.CaptureId!)))
                report.ShopOnly.Add(new ShopOnlyItem(p.OrderId, "capture", p.CaptureId!, p.CapturedAmount ?? 0m, p.CapturedAt));

            var recentRefunds = await _db.OrderRefunds.AsNoTracking().Where(r => r.CreatedAt >= from && r.CreatedAt <= to).ToListAsync(ct);
            var owners = await _db.OrderPayments.AsNoTracking()
                .Where(p => recentRefunds.Select(r => r.OrderPaymentId).Contains(p.Id)).ToDictionaryAsync(p => p.Id, ct);
            foreach (var r in recentRefunds.Where(r => !seen.Contains(r.PayPalRefundId)))
                report.ShopOnly.Add(new ShopOnlyItem(owners.TryGetValue(r.OrderPaymentId, out var o) ? o.OrderId : 0, "refund", r.PayPalRefundId, r.Amount, r.CreatedAt));

            report.AuthorizedNotYetCaptured = await _db.OrderPayments.AsNoTracking()
                .Where(p => p.Status == ApplicationCore.Entities.OrderAggregate.OrderPaymentStatus.Authorized && p.AuthorizedAt >= from && p.AuthorizedAt <= to)
                .Select(p => p.OrderId).ToListAsync(ct);
        }
        return report;
    }

    private static int? ParseOrderHint(string? custom) =>
        custom is not null && custom.StartsWith("eshop-order-") && int.TryParse(custom["eshop-order-".Length..], out var id) ? id : null;
}

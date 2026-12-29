using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record PayPalTransactionDto(string? TransactionId, string? ReferenceId, string? EventCode, string? InitiatedAt, string? Amount, string? Currency, string? Fee, string? Status, string? InvoiceId, string? CustomField, int? OrderId, string Match);

public record EshopPaymentDto(int OrderId, string Kind, string PayPalId, decimal Amount, string Currency, DateTimeOffset At, bool PossiblyWithinReportingLag);

public record ReconciliationReport(
    DateTimeOffset From, DateTimeOffset To,
    bool Complete, int WindowsRequested, int WindowsCompleted, int PagesRead, int TransactionsRead,
    List<PayPalTransactionDto> Matched,
    List<PayPalTransactionDto> InPayPalNotInEshop,
    List<EshopPaymentDto> InEshopNotInPayPal,
    List<string> Mismatches,
    string Note);

/// <summary>
/// PayPal's own transaction record for a range, walked page by page and window by window (PayPal allows at most 31 days
/// per search), lined up against the captures and refunds eShop stored.
/// </summary>
public class ReconciliationService
{
    private const int MaxPagesPerWindow = 200;
    private const int MaxWindows = 24;
    private readonly PayPalGateway _paypal;
    private readonly CatalogContext _db;
    private readonly ILogger<ReconciliationService> _logger;

    public ReconciliationService(PayPalGateway paypal, CatalogContext db, ILogger<ReconciliationService> logger)
    {
        _paypal = paypal; _db = db; _logger = logger;
    }

    public async Task<ReconciliationReport> ReportAsync(DateTimeOffset from, DateTimeOffset to)
    {
        from = TrimSeconds(from); to = TrimSeconds(to);
        if (to <= from) throw new PaymentException(400, "invalid_range", "'to' must be after 'from'.");

        var windows = new List<(DateTimeOffset S, DateTimeOffset E)>();
        for (var s = from; s < to; s = s.AddDays(30))
        {
            var e = s.AddDays(30) < to ? s.AddDays(30) : to;
            windows.Add((s, e));
        }
        if (windows.Count > MaxWindows)
            throw new PaymentException(400, "range_too_large", $"The range is limited to {MaxWindows * 30} days per report.");

        var txns = new List<Models.PayPalTxn>();
        var pages = 0; var completedWindows = 0;
        foreach (var (s, e) in windows)
        {
            var page = 1; var totalPages = 1;
            while (page <= totalPages)
            {
                if (page > MaxPagesPerWindow)
                    return Build(from, to, false, windows.Count, completedWindows, pages, txns, "Stopped at the page cap; narrow the range.");
                var r = await _paypal.SearchTransactions(Iso(s), Iso(e), page);
                pages++;
                totalPages = r.TotalPages ?? 1;
                foreach (var d in r.TransactionDetails ?? [])
                {
                    var i = d.TransactionInfo; if (i is null) continue;
                    txns.Add(new Models.PayPalTxn(i.TransactionId, i.PaypalReferenceId, i.TransactionEventCode, i.TransactionInitiationDate,
                        i.TransactionAmount?.Value, i.TransactionAmount?.CurrencyCode, i.FeeAmount?.Value, i.TransactionStatus, i.InvoiceId, i.CustomField));
                }
                page++;
            }
            completedWindows++;
        }
        return Build(from, to, true, windows.Count, completedWindows, pages, txns, null);
    }

    private ReconciliationReport Build(DateTimeOffset from, DateTimeOffset to, bool complete, int windows, int done, int pages, List<Models.PayPalTxn> txns, string? note)
    {
        // eShop side: captures and refunds that PayPal should have seen in this range.
        var payments = _db.OrderPayments.Include(p => p.Refunds).AsNoTracking().ToList();
        var eshop = new List<EshopPaymentDto>();
        var byId = new Dictionary<string, (int OrderId, string Kind, decimal Amount)>();
        foreach (var p in payments)
        {
            if (p.CaptureId is not null)
            {
                byId[p.CaptureId] = (p.OrderId, "capture", p.CapturedAmount ?? p.Amount);
                if (p.CapturedAt is { } at && at >= from.AddHours(-1) && at <= to.AddHours(1))
                    eshop.Add(new EshopPaymentDto(p.OrderId, "capture", p.CaptureId, p.CapturedAmount ?? p.Amount, p.Currency, at, false));
            }
            foreach (var r in p.Refunds)
            {
                byId[r.PayPalRefundId] = (p.OrderId, "refund", r.Amount);
                if (r.CreatedAt >= from.AddHours(-1) && r.CreatedAt <= to.AddHours(1))
                    eshop.Add(new EshopPaymentDto(p.OrderId, "refund", r.PayPalRefundId, r.Amount, r.Currency, r.CreatedAt, false));
            }
        }

        var seen = new HashSet<string>();
        var matched = new List<PayPalTransactionDto>(); var onlyPayPal = new List<PayPalTransactionDto>(); var mismatches = new List<string>();
        foreach (var t in txns)
        {
            (int OrderId, string Kind, decimal Amount) hit = default; var found = false;
            if (t.Id is not null && byId.TryGetValue(t.Id, out hit)) { found = true; seen.Add(t.Id); }
            if (found)
            {
                var amt = Math.Abs(PayPalGateway.ParseMoney(t.Amount));
                if (amt != hit.Amount) mismatches.Add($"Order {hit.OrderId} {hit.Kind} {t.Id}: PayPal {amt:0.00} vs eShop {hit.Amount:0.00}");
                matched.Add(ToDto(t, hit.OrderId, "matched " + hit.Kind));
            }
            else
            {
                var viaRef = t.ReferenceId is not null && byId.TryGetValue(t.ReferenceId, out var refHit) ? (int?)refHit.OrderId : null;
                onlyPayPal.Add(ToDto(t, viaRef, viaRef is null ? "unknown to eShop" : "linked to an eShop order but not recorded"));
            }
        }

        var lagCutoff = DateTimeOffset.UtcNow.AddHours(-3);
        var onlyEshop = eshop.Where(e => !seen.Contains(e.PayPalId)).Select(e => e with { PossiblyWithinReportingLag = e.At > lagCutoff }).ToList();
        return new ReconciliationReport(from, to, complete, windows, done, pages, txns.Count, matched, onlyPayPal, onlyEshop, mismatches,
            note ?? "PayPal's transaction reporting can lag live activity by up to three hours; recent items may appear only on one side.");
    }

    private static PayPalTransactionDto ToDto(Models.PayPalTxn t, int? orderId, string match) =>
        new(t.Id, t.ReferenceId, t.EventCode, t.Initiated, t.Amount, t.Currency, t.Fee, t.Status, t.InvoiceId, t.Custom, orderId, match);

    private static DateTimeOffset TrimSeconds(DateTimeOffset d) => new(d.UtcDateTime.Ticks - d.UtcDateTime.Ticks % TimeSpan.TicksPerSecond, TimeSpan.Zero);
    private static string Iso(DateTimeOffset d) => d.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static class Models
    {
        public record PayPalTxn(string? Id, string? ReferenceId, string? EventCode, string? Initiated, string? Amount, string? Currency, string? Fee, string? Status, string? InvoiceId, string? Custom);
    }
}

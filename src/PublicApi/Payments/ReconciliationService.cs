using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using PayPalServerSdk;
using PayPalServerSdk.Requests.TransactionSearch;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class ReconciliationService
{
    private const int WindowDays = 30;          // PayPal rejects ranges over 31 days
    private const int PageSize = 500;
    private const int MaxPagesPerWindow = 200;
    private const int MaxWindows = 13;          // ~1 year per report
    private readonly CatalogContext _db;
    private readonly PayPalServerSdkClient _paypal;
    private readonly ILogger<ReconciliationService> _logger;

    public ReconciliationService(CatalogContext db, PayPalServerSdkClient paypal, ILogger<ReconciliationService> logger)
    {
        _db = db; _paypal = paypal; _logger = logger;
    }

    private static string Iso(DateTimeOffset d) => d.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    public async Task<object> ReportAsync(DateTimeOffset from, DateTimeOffset to)
    {
        if (to <= from) throw new PaymentException(400, "'to' must be after 'from'.");
        var windows = (int)Math.Ceiling((to - from).TotalDays / WindowDays);
        if (windows > MaxWindows) throw new PaymentException(400, $"The range is too large; request at most {MaxWindows * WindowDays} days at a time.");

        var seen = new List<(string Id, string? Invoice, string? Event, string? Status, string? Amount, string? Currency, string? Date)>();
        var pages = 0;
        string? lastRefreshed = null;
        var complete = true;
        string? incompleteReason = null;

        for (var w = 0; w < windows && complete; w++)
        {
            var start = from.AddDays(w * WindowDays);
            var end = w == windows - 1 ? to : from.AddDays((w + 1) * WindowDays);
            for (var page = 1; ; page++)
            {
                if (page > MaxPagesPerWindow) { complete = false; incompleteReason = $"page cap reached in window {w + 1}"; break; }
                var pageNo = page;
                var res = await PayPalCall.RunAsync(_logger, "SearchTransactions", false, ct => _paypal.TransactionSearch.SearchTransactions(
                    new SearchTransactionsRequest { StartDate = Iso(start), EndDate = Iso(end), PageSize = PageSize, Page = pageNo }, cancellationToken: ct));
                pages++;
                lastRefreshed ??= res.LastRefreshedDatetime?.ToString();
                var details = res.TransactionDetails ?? [];
                foreach (var d in details)
                {
                    var t = d.TransactionInfo;
                    if (t?.TransactionId is null) continue;
                    seen.Add((t.TransactionId, t.InvoiceId, t.TransactionEventCode, t.TransactionStatus,
                        t.TransactionAmount?.Value, t.TransactionAmount?.CurrencyCode, t.TransactionInitiationDate?.ToString()));
                }
                var totalPages = res.TotalPages ?? page;
                if (page >= totalPages || details.Count == 0) break;
            }
        }

        var payments = await _db.OrderPayments.AsNoTracking().Where(p => p.CaptureId != null).ToListAsync();
        var refunds = await _db.PaymentRefunds.AsNoTracking().ToListAsync();
        var byCapture = payments.ToDictionary(p => p.CaptureId!);
        var byRefund = refunds.GroupBy(r => r.RefundId).ToDictionary(g => g.Key, g => g.First());

        var matched = new List<object>();
        var paypalOnly = new List<object>();
        var matchedCaptures = new HashSet<string>();
        var matchedRefunds = new HashSet<string>();
        foreach (var t in seen)
        {
            int? orderId = null; string kind = "";
            if (byCapture.TryGetValue(t.Id, out var cp)) { orderId = cp.OrderId; kind = "capture"; matchedCaptures.Add(t.Id); }
            else if (byRefund.TryGetValue(t.Id, out var rf)) { orderId = rf.OrderId; kind = "refund"; matchedRefunds.Add(t.Id); }
            else if (t.Invoice is { } inv && payments.FirstOrDefault(p => p.InvoiceBase.Length > 0 && inv.StartsWith(p.InvoiceBase)) is { } ip) { orderId = ip.OrderId; kind = "invoice"; }
            var row = new { transactionId = t.Id, eventCode = t.Event, status = t.Status, amount = t.Amount, currency = t.Currency, date = t.Date, invoiceId = t.Invoice };
            if (orderId is null) paypalOnly.Add(row);
            else matched.Add(new { paypal = row, orderId, matchedBy = kind });
        }

        // eShop's side of the same range: recorded captures/refunds PayPal did not list
        var eshopOnly = new List<object>();
        foreach (var p in payments.Where(p => p.CapturedAt >= from && p.CapturedAt <= to && !matchedCaptures.Contains(p.CaptureId!)
                                              && !seen.Any(s => s.Invoice != null && p.InvoiceBase.Length > 0 && s.Invoice.StartsWith(p.InvoiceBase))))
            eshopOnly.Add(new { kind = "capture", orderId = p.OrderId, id = p.CaptureId, amount = p.CapturedAmount, currency = p.Currency });
        foreach (var r in refunds.Where(r => r.CreatedAt >= from && r.CreatedAt <= to && !matchedRefunds.Contains(r.RefundId)))
            eshopOnly.Add(new { kind = "refund", orderId = r.OrderId, id = r.RefundId, amount = r.Amount, currency = r.Currency });

        return new
        {
            from, to, complete, incompleteReason, windows, pagesFetched = pages, transactionsFromPayPal = seen.Count,
            payPalLastRefreshed = lastRefreshed,
            note = "PayPal transaction reporting lags live activity; eshopOnly entries inside the lag period may appear in a later report.",
            matched, paypalOnly, eshopOnly,
        };
    }
}

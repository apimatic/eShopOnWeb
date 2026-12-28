using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using PayPalServerSdk;
using PayPalServerSdk.Core.ErrorResponse;
using PayPalServerSdk.Core.Exceptions;
using PayPalServerSdk.Models;
using PayPalServerSdk.Requests.TransactionSearch;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record ReconciliationRow(string Kind, string? PayPalTransactionId, string? EventCode, string? Status, decimal? PayPalAmount, string? Currency,
    string? InvoiceId, int? OrderId, string? LocalReference, decimal? LocalAmount, string? Note);
public record TruncatedWindow(DateTimeOffset From, DateTimeOffset To, string Reason);
public record ReconciliationReport(DateTimeOffset From, DateTimeOffset To, bool Complete, int WindowsRead, int PagesRead,
    int PayPalTransactions, int Matched, IReadOnlyList<ReconciliationRow> Rows, IReadOnlyList<TruncatedWindow> TruncatedWindows, string Note);

/// <summary>PayPal's own transaction record for a range, lined up with eShop orders in both directions.</summary>
public class ReconciliationService
{
    private const int MaxWindowDays = 30;      // PayPal allows 31 per call
    private const int MaxRangeDays = 366;
    private const int PageSize = 500;
    private const int MaxPagesPerWindow = 200;
    private static readonly Regex Invoice = new(@"^ESHOP-(\d+)", RegexOptions.Compiled);

    private readonly CatalogContext _db;
    private readonly PayPalServerSdkClient _paypal;
    private readonly ILogger<ReconciliationService> _log;

    public ReconciliationService(CatalogContext db, PayPalServerSdkClient paypal, ILogger<ReconciliationService> log)
    { _db = db; _paypal = paypal; _log = log; }

    public async Task<ReconciliationReport> RunAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        if (to <= from) throw PaymentProblem.Invalid("'to' must be after 'from'.");
        if ((to - from).TotalDays > MaxRangeDays) throw PaymentProblem.Invalid($"The range may not exceed {MaxRangeDays} days.");
        from = from.ToUniversalTime(); to = to.ToUniversalTime();

        var txns = new List<TransactionInformation>();
        var truncated = new List<TruncatedWindow>();
        int windows = 0, pages = 0;
        for (var start = from; start < to; start = start.AddDays(MaxWindowDays))
        {
            var end = start.AddDays(MaxWindowDays) < to ? start.AddDays(MaxWindowDays) : to;
            windows++;
            var page = 1;
            while (true)
            {
                if (page > MaxPagesPerWindow) { truncated.Add(new TruncatedWindow(start, end, "page cap reached")); break; }
                SearchResponse res;
                try
                {
                    res = await _paypal.TransactionSearch.SearchTransactions(new SearchTransactionsRequest
                    {
                        StartDate = Iso(start), EndDate = Iso(end), PageSize = PageSize, Page = page, Fields = "transaction_info"
                    }, cancellationToken: ct);
                }
                catch (ApiException<RawError> ex)
                {
                    _log.LogWarning("Transaction search failed: HTTP {Status}", (int)ex.StatusCode);
                    truncated.Add(new TruncatedWindow(start, end, $"PayPal answered HTTP {(int)ex.StatusCode} on page {page}"));
                    break;
                }
                catch (ApiException ex)
                {
                    truncated.Add(new TruncatedWindow(start, end, $"unreadable PayPal answer (HTTP {(int)ex.StatusCode}) on page {page}"));
                    break;
                }
                catch (SdkConnectionException)
                {
                    truncated.Add(new TruncatedWindow(start, end, $"PayPal unreachable on page {page}"));
                    break;
                }
                pages++;
                foreach (var d in res.TransactionDetails ?? Array.Empty<TransactionDetails>())
                    if (d.TransactionInfo is not null) txns.Add(d.TransactionInfo);
                if (page >= (res.TotalPages ?? 1)) break;
                page++;
            }
        }

        var payments = await _db.OrderPayments.Include(p => p.Refunds).ToListAsync(ct);
        var byCapture = payments.Where(p => p.CaptureId != null).ToDictionary(p => p.CaptureId!, p => p);
        var refundIds = new Dictionary<string, (Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate.PaymentRefund r, Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate.OrderPayment p)>();
        foreach (var p in payments) foreach (var r in p.Refunds) refundIds[r.PayPalRefundId] = (r, p);
        var seenCaptures = new HashSet<string>();
        var seenRefunds = new HashSet<string>();
        var rows = new List<ReconciliationRow>();
        var matched = 0;

        foreach (var t in txns)
        {
            var id = t.TransactionId;
            var amount = PayPalGateway.ParseMoney(t.TransactionAmount?.Value);
            decimal? abs = amount is null ? null : Math.Abs(amount.Value);
            var cur = t.TransactionAmount?.CurrencyCode;
            string? status = t.TransactionStatus;

            if (id is not null && byCapture.TryGetValue(id, out var cp))
            {
                seenCaptures.Add(id);
                if (abs == cp.CapturedAmount) { matched++; rows.Add(new("matched", id, t.TransactionEventCode, status, amount, cur, t.InvoiceId, cp.OrderId, cp.CaptureId, cp.CapturedAmount, null)); }
                else rows.Add(new("amount_differs", id, t.TransactionEventCode, status, amount, cur, t.InvoiceId, cp.OrderId, cp.CaptureId, cp.CapturedAmount, "PayPal and eShop disagree on the captured amount"));
            }
            else if (id is not null && refundIds.TryGetValue(id, out var rf))
            {
                seenRefunds.Add(id);
                if (abs == rf.r.Amount) { matched++; rows.Add(new("matched", id, t.TransactionEventCode, status, amount, cur, t.InvoiceId, rf.p.OrderId, rf.r.PayPalRefundId, rf.r.Amount, null)); }
                else rows.Add(new("amount_differs", id, t.TransactionEventCode, status, amount, cur, t.InvoiceId, rf.p.OrderId, rf.r.PayPalRefundId, rf.r.Amount, "PayPal and eShop disagree on the refund amount"));
            }
            else
            {
                int? orderFromInvoice = t.InvoiceId is not null && Invoice.Match(t.InvoiceId) is { Success: true } m ? int.Parse(m.Groups[1].Value) : null;
                rows.Add(new("paypal_only", id, t.TransactionEventCode, status, amount, cur, t.InvoiceId, orderFromInvoice, null, null,
                    orderFromInvoice is null ? "PayPal knows this transaction; eShop has no matching order payment"
                                             : "Carries an eShop invoice id but eShop has no matching capture/refund recorded"));
            }
        }

        // eShop money movements inside the range that PayPal's list does not show.
        foreach (var p in payments)
        {
            if (p.CaptureId is not null && p.CapturedAt is { } at && at >= from && at <= to && !seenCaptures.Contains(p.CaptureId))
                rows.Add(new("local_only", null, null, p.CaptureStatus, null, p.Currency, null, p.OrderId, p.CaptureId, p.CapturedAmount,
                    "eShop recorded this capture but it is not in PayPal's transaction list for the range (reporting can lag live activity)"));
            foreach (var r in p.Refunds.Where(r => r.CreatedAt >= from && r.CreatedAt <= to && !seenRefunds.Contains(r.PayPalRefundId)))
                rows.Add(new("local_only", null, null, r.Status, null, p.Currency, null, p.OrderId, r.PayPalRefundId, r.Amount,
                    "eShop recorded this refund but it is not in PayPal's transaction list for the range (reporting can lag live activity)"));
        }

        return new ReconciliationReport(from, to, truncated.Count == 0, windows, pages, txns.Count, matched, rows, truncated,
            "PayPal transaction reporting lags live activity; recent payments may legitimately be missing from the PayPal side.");
    }

    private static string Iso(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);
}

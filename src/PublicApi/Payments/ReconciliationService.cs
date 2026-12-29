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

public record PayPalTransactionView(string? TransactionId, string? EventCode, string? Status, string? Amount, string? Currency, string? Fee,
    DateTimeOffset? InitiatedAt, string? InvoiceId, string? CustomField, int? OrderId, string? MatchedBy, int? ReferencedOrderId);

public record EshopOnlyView(int OrderId, string Kind, string Reference, decimal Amount, DateTimeOffset? At, string Note);

public record ReconciliationReport(DateTimeOffset From, DateTimeOffset To, bool Complete, IReadOnlyList<string> Warnings, IReadOnlyList<string> Notes,
    int Windows, int PagesRead, int PayPalTransactionCount,
    IReadOnlyList<PayPalTransactionView> Matched, IReadOnlyList<PayPalTransactionView> PayPalOnly, IReadOnlyList<EshopOnlyView> EshopOnly);

/// <summary>
/// Lines up PayPal's own transaction report for a date range against eShop's payments. Covers the whole range:
/// every page of every (at most 31-day) window. <see cref="ReconciliationReport.Complete"/> says whether the answer is the whole truth.
/// </summary>
public class ReconciliationService
{
    private const int PageSize = 500;
    private const int MaxPagesPerWindow = 200;          // runaway-loop backstop (100k transactions per window)
    private static readonly TimeSpan MaxWindow = TimeSpan.FromDays(31);
    private static readonly TimeSpan MaxRange = TimeSpan.FromDays(366);

    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly ILogger<ReconciliationService> _logger;

    public ReconciliationService(CatalogContext db, PayPalGateway paypal, ILogger<ReconciliationService> logger)
    {
        _db = db;
        _paypal = paypal;
        _logger = logger;
    }

    private static string Stamp(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    public async Task<ReconciliationReport> RunAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken requestAborted)
    {
        if (to <= from) throw PaymentException.Invalid("'to' must be after 'from'.");
        if (to - from > MaxRange) throw PaymentException.Invalid("The range may not exceed 366 days.");
        using var budget = PaymentBudget.ForRead(requestAborted);
        var ct = budget.Token;

        var warnings = new List<string>();
        var notes = new List<string>();
        var complete = true;
        var transactions = new List<TransactionInformation>();
        int windows = 0, pages = 0;

        for (var start = from; start < to; start += MaxWindow)
        {
            var end = start + MaxWindow < to ? start + MaxWindow : to;
            windows++;
            try
            {
                for (var page = 1; ; page++)
                {
                    if (page > MaxPagesPerWindow)
                    {
                        complete = false;
                        warnings.Add($"Window {Stamp(start)}..{Stamp(end)} stopped at the page ceiling ({MaxPagesPerWindow} pages); narrow the range.");
                        break;
                    }
                    var (r, note) = await _paypal.SearchTransactionsAsync(Stamp(start), Stamp(end), page, PageSize, ct);
                    pages++;
                    if (note is not null) notes.Add(note);
                    transactions.AddRange((r.TransactionDetails ?? Array.Empty<TransactionDetails>())
                        .Select(d => d.TransactionInfo).Where(t => t is not null)!);
                    if (r.TotalPages is not { } total || page >= total) break;
                }
            }
            catch (PaymentException ex)
            {
                complete = false;
                warnings.Add($"Window {Stamp(start)}..{Stamp(end)} could not be read from PayPal: {ex.Message}");
                _logger.LogError("Reconciliation window failed: HTTP {Status} {Code}", ex.StatusCode, ex.Code);
            }
        }

        var ids = transactions.Select(t => t.TransactionId).Where(i => i is not null).Select(i => i!).Distinct().ToList();
        var byCapture = await _db.OrderPayments.AsNoTracking().Where(p => p.CaptureId != null && ids.Contains(p.CaptureId)).ToListAsync(ct);
        var refundRows = await _db.PaymentRefunds.AsNoTracking().Where(r => r.PayPalRefundId != null && ids.Contains(r.PayPalRefundId)).ToListAsync(ct);

        var matched = new List<PayPalTransactionView>();
        var paypalOnly = new List<PayPalTransactionView>();
        var seenCaptureIds = new HashSet<string>();
        var seenRefundIds = new HashSet<string>();
        foreach (var t in transactions)
        {
            int? orderId = null;
            string? by = null;
            if (t.TransactionId is { } id)
            {
                if (byCapture.FirstOrDefault(p => p.CaptureId == id) is { } p) { orderId = p.OrderId; by = "captureId"; seenCaptureIds.Add(id); }
                else if (refundRows.FirstOrDefault(r => r.PayPalRefundId == id) is { } r) { orderId = r.OrderId; by = "refundId"; seenRefundIds.Add(id); }
            }
            // Second tier, for when PayPal's transaction id is not the capture/refund id: the order the transaction names in its
            // custom field / invoice id must hold a capture that the transaction's reference id or amount agrees with.
            // A reference to an eShop order that eShop's own records do not bear out stays PayPal-only, with the order as a hint.
            int? referenced = null;
            if (orderId is null)
            {
                var hint = TryOrderId(t.CustomField) ?? TryOrderId(t.InvoiceId);
                if (hint is { } h)
                {
                    var pay = await _db.OrderPayments.AsNoTracking().FirstOrDefaultAsync(p => p.OrderId == h, ct);
                    if (pay?.CaptureId is not null)
                    {
                        referenced = h;
                        var amount = PaymentFormat.ParseAmount(t.TransactionAmount?.Value);
                        var refundAmounts = await _db.PaymentRefunds.AsNoTracking().Where(r => r.OrderId == h).Select(r => r.Amount).ToListAsync(ct);
                        var agrees = t.PaypalReferenceId == pay.CaptureId
                                     || (amount is { } a && (a == pay.CapturedAmount || refundAmounts.Contains(Math.Abs(a))));
                        if (agrees) { orderId = h; by = "customField+" + (t.PaypalReferenceId == pay.CaptureId ? "reference" : "amount"); seenCaptureIds.Add(pay.CaptureId); }
                    }
                    else if (await _db.Orders.AnyAsync(o => o.Id == h, ct)) referenced = h;
                }
            }

            var view = new PayPalTransactionView(t.TransactionId, t.TransactionEventCode, t.TransactionStatus,
                t.TransactionAmount?.Value, t.TransactionAmount?.CurrencyCode, t.FeeAmount?.Value,
                PaymentFormat.ParseTime(t.TransactionInitiationDate), t.InvoiceId, t.CustomField, orderId, by, referenced);
            (orderId is null ? paypalOnly : matched).Add(view);
        }

        // eShop captures/refunds recorded in the range that PayPal's report does not show.
        var fromUtc = from.ToUniversalTime();
        var toUtc = to.ToUniversalTime();
        var eshopOnly = new List<EshopOnlyView>();
        var captured = await _db.OrderPayments.AsNoTracking().Where(p => p.CaptureId != null).ToListAsync(ct);
        foreach (var p in captured.Where(p => p.CapturedAt >= fromUtc && p.CapturedAt < toUtc && !seenCaptureIds.Contains(p.CaptureId!)))
            eshopOnly.Add(new EshopOnlyView(p.OrderId, "capture", p.CaptureId!, p.CapturedAmount ?? p.Total, p.CapturedAt,
                "eShop recorded this capture but PayPal's report has no such transaction (PayPal reporting can lag live activity by up to a few hours)."));
        var refundsInRange = (await _db.PaymentRefunds.AsNoTracking().Where(r => r.PayPalRefundId != null).ToListAsync(ct))
            .Where(r => r.CreatedAt >= fromUtc && r.CreatedAt < toUtc && !seenRefundIds.Contains(r.PayPalRefundId!));
        foreach (var r in refundsInRange)
            eshopOnly.Add(new EshopOnlyView(r.OrderId, "refund", r.PayPalRefundId!, r.Amount, r.CreatedAt,
                "eShop recorded this refund but PayPal's report has no such transaction (PayPal reporting can lag live activity by up to a few hours)."));

        return new ReconciliationReport(from, to, complete, warnings, notes, windows, pages, transactions.Count, matched, paypalOnly, eshopOnly);
    }

    private static int? TryOrderId(string? reference)
    {
        if (string.IsNullOrWhiteSpace(reference)) return null;
        var r = reference.Trim();
        foreach (var prefix in new[] { "ESHOP-", "eshop-order-" })
            if (r.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && int.TryParse(r[prefix.Length..], out var id)) return id;
        return null;
    }
}

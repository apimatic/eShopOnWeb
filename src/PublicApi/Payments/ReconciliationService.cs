using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using PayPalServerSdk;
using PayPalServerSdk.Requests.TransactionSearch;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record PayPalTransactionDto(string TransactionId, string? ReferenceId, string? EventCode, string? Status,
    string? InitiatedAt, decimal? Amount, string? Currency, decimal? Fee, string? InvoiceId, string? CustomField,
    int? OrderId, string Match);

public record EshopPaymentDto(int OrderId, string Kind, string PayPalId, decimal Amount, string Currency, DateTimeOffset At, string Match);

public record ReconciliationReport(DateTimeOffset From, DateTimeOffset To, bool Complete, string? IncompleteReason,
    int Windows, int PayPalTransactionCount, int Matched,
    List<PayPalTransactionDto> PayPalOnly, List<EshopPaymentDto> EshopOnly, List<ReconciliationMismatch> AmountMismatches,
    List<PayPalTransactionDto> PayPalTransactions, List<EshopPaymentDto> AuthorizedNotCaptured);

public record ReconciliationMismatch(string PayPalId, int OrderId, decimal PayPalAmount, decimal EshopAmount, string Currency);

/// <summary>
/// PayPal's own transaction record for a range, lined up against eShop orders in both directions.
/// The range is cut into windows of at most 31 days (PayPal's limit) and every page of every window is read.
/// </summary>
public class ReconciliationService
{
    private const int PageSize = 500;
    private const int MaxWindows = 60;          // ~5 years
    private const int MaxPagesPerWindow = 200;  // 100k transactions per window
    private static readonly TimeSpan Window = TimeSpan.FromDays(30);
    private static readonly TimeSpan Grace = TimeSpan.FromDays(1); // local/PayPal timestamps differ slightly at range edges

    private readonly CatalogContext _db;
    private readonly PayPalServerSdkClient _client;
    private readonly PayPalCaller _pp;
    private readonly PayPalSettings _settings;
    private readonly ILogger<ReconciliationService> _log;

    public ReconciliationService(CatalogContext db, PayPalServerSdkClient client, PayPalCaller pp, PayPalSettings settings,
        ILogger<ReconciliationService> log)
    {
        _db = db; _client = client; _pp = pp; _settings = settings; _log = log;
    }

    private static string Rfc3339(DateTimeOffset t) => t.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    public async Task<ReconciliationReport> RunAsync(DateTimeOffset from, DateTimeOffset to)
    {
        if (to <= from) throw new PaymentException(400, "invalid_range", "'to' must be later than 'from'.");
        from = from.ToUniversalTime(); to = to.ToUniversalTime();

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var ct = cts.Token;

        var txns = new List<PayPalServerSdk.Models.TransactionInformation>();
        var complete = true;
        string? reason = null;
        var windows = 0;
        try
        {
            for (var start = from; start < to; start += Window)
            {
                if (windows >= MaxWindows) { complete = false; reason = $"range exceeds {MaxWindows} windows of {Window.TotalDays} days; PayPal data after {Rfc3339(start)} was not read"; break; }
                windows++;
                var end = start + Window < to ? start + Window : to;
                var page = 1;
                var totalPages = 1;
                while (page <= totalPages)
                {
                    if (page > MaxPagesPerWindow) { complete = false; reason = $"window starting {Rfc3339(start)} has more than {MaxPagesPerWindow} pages"; break; }
                    var p = page;
                    var s = start;
                    var resp = await _pp.RunRaw("SearchTransactions", () => _client.TransactionSearch.SearchTransactions(new SearchTransactionsRequest
                    {
                        StartDate = Rfc3339(s),
                        EndDate = Rfc3339(end),
                        PageSize = PageSize,
                        Page = p
                    }, cancellationToken: ct), ct);
                    txns.AddRange((resp.TransactionDetails ?? []).Select(d => d.TransactionInfo).Where(i => i?.TransactionId is not null)!);
                    totalPages = resp.TotalPages ?? 1;
                    page++;
                }
            }
        }
        catch (PayPalFailure f)
        {
            // Never a silent short list: a failed page makes the report incomplete and says why.
            complete = false;
            reason = $"PayPal transaction search failed ({f.Status?.ToString() ?? "no response"}{(f.Issue is null ? "" : ", " + f.Issue)}); the PayPal side is partial";
            _log.LogWarning("Reconciliation partial: {Reason}", reason);
        }

        return await BuildAsync(from, to, txns, complete, reason, windows, ct);
    }

    private async Task<ReconciliationReport> BuildAsync(DateTimeOffset from, DateTimeOffset to,
        List<PayPalServerSdk.Models.TransactionInformation> txns, bool complete, string? reason, int windows, CancellationToken ct)
    {
        var payments = await _db.OrderPayments.AsNoTracking().ToListAsync(ct);
        var refunds = await _db.OrderRefunds.AsNoTracking().ToListAsync(ct);
        var lo = from - Grace; var hi = to + Grace;

        // eShop's own record: what we believe PayPal moved, keyed by the PayPal id we stored.
        var local = new List<EshopPaymentDto>();
        foreach (var p in payments.Where(p => p.CaptureId is not null && p.CapturedAt >= lo && p.CapturedAt <= hi))
            local.Add(new EshopPaymentDto(p.OrderId, "capture", p.CaptureId!, p.CapturedAmount ?? 0, p.Currency, p.CapturedAt!.Value, "pending"));
        foreach (var r in refunds.Where(r => r.CreatedAt >= lo && r.CreatedAt <= hi && r.Status is not ("FAILED" or "CANCELLED")))
            local.Add(new EshopPaymentDto(r.OrderId, "refund", r.PayPalRefundId, r.Amount, r.Currency, r.CreatedAt, "pending"));
        var byPayPalId = local.ToDictionary(l => l.PayPalId, l => l);

        // Every id eShop knows for an order, so PayPal rows referencing one (authorization, PayPal order) still link to it.
        var orderByAnyId = new Dictionary<string, int>();
        foreach (var p in payments)
            foreach (var id in new[] { p.CaptureId, p.AuthorizationId, p.PayPalOrderId }.Where(i => i is not null))
                orderByAnyId[id!] = p.OrderId;
        foreach (var r in refunds) orderByAnyId[r.PayPalRefundId] = r.OrderId;

        var matchedIds = new HashSet<string>();
        var rows = new List<PayPalTransactionDto>();
        var mismatches = new List<ReconciliationMismatch>();
        foreach (var t in txns)
        {
            var id = t.TransactionId!;
            var amount = MoneyFormat.Parse(t.TransactionAmount?.Value);
            int? orderId = null;
            var match = "paypal-only";
            if (byPayPalId.TryGetValue(id, out var l))
            {
                orderId = l.OrderId; match = "matched"; matchedIds.Add(id);
                // refunds appear negative at PayPal
                if (amount is { } a && Math.Abs(a) != l.Amount && t.TransactionAmount?.CurrencyCode == l.Currency)
                    mismatches.Add(new ReconciliationMismatch(id, l.OrderId, Math.Abs(a), l.Amount, l.Currency));
            }
            else if (t.PaypalReferenceId is { } rid && orderByAnyId.TryGetValue(rid, out var o))
            {
                orderId = o; match = "linked"; // references an eShop payment id (e.g. a fee or related row) - not a gap
            }
            else if (int.TryParse(t.CustomField?.Replace("eshop-order-", ""), out var co) && payments.Any(p => p.OrderId == co))
            {
                orderId = co; match = "linked";
            }
            rows.Add(new PayPalTransactionDto(id, t.PaypalReferenceId, t.TransactionEventCode, t.TransactionStatus,
                t.TransactionInitiationDate, amount, t.TransactionAmount?.CurrencyCode, MoneyFormat.Parse(t.FeeAmount?.Value),
                t.InvoiceId, t.CustomField, orderId, match));
        }

        var paypalOnly = rows.Where(r => r.Match == "paypal-only").ToList();
        var eshopOnly = complete
            ? local.Where(l => !matchedIds.Contains(l.PayPalId)).Select(l => l with { Match = "eshop-only" }).ToList()
            : new List<EshopPaymentDto>(); // with a partial PayPal side "missing at PayPal" cannot be claimed
        var authorizedOnly = payments.Where(p => p.AuthorizationId is not null && p.CaptureId is null
                                                 && p.AuthorizedAt >= lo && p.AuthorizedAt <= hi)
            .Select(p => new EshopPaymentDto(p.OrderId, "authorization", p.AuthorizationId!, p.AuthorizedAmount ?? 0, p.Currency,
                p.AuthorizedAt!.Value, "authorized-not-captured")).ToList();

        return new ReconciliationReport(from, to, complete, reason, windows, txns.Count, matchedIds.Count,
            paypalOnly, eshopOnly, mismatches, rows, authorizedOnly);
    }
}

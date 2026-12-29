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
using PayPalServerSdk.Core.ErrorResponse;
using PayPalServerSdk.Core.Exceptions;
using PayPalServerSdk.Requests.TransactionSearch;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record ReconciliationRow(
    string Status, string? PayPalTransactionId, string? PayPalReferenceId, string? EventCode, string? PayPalStatus,
    decimal? PayPalAmount, string? Currency, DateTimeOffset? Date, int? OrderId, string? LocalKind, string? LocalId, decimal? LocalAmount, string? Note);

public record ReconciliationReport(
    DateTimeOffset From, DateTimeOffset To, int PayPalTransactions, int Matched, int PayPalOnly, int LocalOnly, int AmountMismatches,
    int WindowsRead, int PagesRead, bool Truncated, string Note, List<ReconciliationRow> Rows);

/// <summary>Lines up PayPal's transaction search with eShop orders in both directions, over the whole range and every page.</summary>
public class ReconciliationService
{
    private static readonly TimeSpan Window = TimeSpan.FromDays(30); // PayPal allows at most 31 days per search
    private const int PageSize = 500;
    private const int MaxPages = 400; // safety ceiling; hitting it sets Truncated
    private const int MaxRangeDays = 366;

    private readonly CatalogContext _db;
    private readonly PayPalServerSdkClient _client;
    private readonly ILogger<ReconciliationService> _log;

    public ReconciliationService(CatalogContext db, PayPalServerSdkClient client, ILogger<ReconciliationService> log)
    {
        _db = db; _client = client; _log = log;
    }

    public async Task<ReconciliationReport> RunAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        from = from.ToUniversalTime(); to = to.ToUniversalTime();
        if (to <= from) throw PaymentException.BadRequest("'to' must be after 'from'.");
        if (to - from > TimeSpan.FromDays(MaxRangeDays)) throw PaymentException.BadRequest($"The range may not exceed {MaxRangeDays} days.");

        var seen = new Dictionary<string, PayPalServerSdk.Models.TransactionInformation>();
        int windows = 0, pages = 0;
        var truncated = false;
        for (var start = from; start < to && !truncated; start += Window)
        {
            var end = start + Window < to ? start + Window : to;
            windows++;
            var page = 1; var total = 1;
            while (page <= total)
            {
                if (pages >= MaxPages) { truncated = true; break; }
                var resp = await SearchAsync(start, end, page, ct);
                pages++;
                total = resp.TotalPages ?? 1;
                foreach (var d in resp.TransactionDetails ?? [])
                    if (d.TransactionInfo?.TransactionId is { } id) seen[id] = d.TransactionInfo;
                page++;
            }
        }

        var payments = await _db.OrderPayments.Where(p => p.CaptureId != null && p.CapturedAt >= from && p.CapturedAt <= to).ToListAsync(ct);
        var refunds = await _db.OrderRefunds.Where(r => r.CreatedAt >= from && r.CreatedAt <= to).ToListAsync(ct);
        var allPayments = await _db.OrderPayments.Where(p => p.CaptureId != null).Select(p => new { p.OrderId, p.CaptureId, p.CapturedAmount }).ToListAsync(ct);
        var captureToOrder = allPayments.ToDictionary(p => p.CaptureId!, p => p);
        var allRefunds = await _db.OrderRefunds.Select(r => new { r.OrderId, r.PayPalRefundId, r.Amount }).ToListAsync(ct);
        var refundToOrder = allRefunds.ToDictionary(r => r.PayPalRefundId, r => r);

        var orderDates = await _db.Orders.Select(o => new { o.Id, o.OrderDate }).ToDictionaryAsync(o => o.Id, o => o.OrderDate.ToUnixTimeMilliseconds(), ct);
        var rows = new List<ReconciliationRow>();
        int matched = 0, ppOnly = 0, mismatches = 0;
        foreach (var (id, t) in seen)
        {
            int? orderId = null; string? kind = null; string? localId = null; decimal? localAmount = null;
            if (captureToOrder.TryGetValue(id, out var cap)) { orderId = cap.OrderId; kind = "capture"; localId = id; localAmount = cap.CapturedAmount; }
            else if (refundToOrder.TryGetValue(id, out var rf)) { orderId = rf.OrderId; kind = "refund"; localId = id; localAmount = rf.Amount; }
            else if (t.PaypalReferenceId is { } rid && captureToOrder.TryGetValue(rid, out var rc)) { orderId = rc.OrderId; kind = "capture-related"; localId = rid; }
            else if (t.InvoiceId is { } inv && InvoiceMatchesLocalOrder(inv, orderDates, out var invOrder)) { orderId = invOrder; kind = "invoice"; localId = inv; }

            var amount = Fmt.ParseAmount(t.TransactionAmount?.Value);
            var date = Fmt.Time(t.TransactionInitiationDate);
            string status; string? note = null;
            if (orderId is null) { status = "PayPalOnly"; ppOnly++; note = "PayPal has this transaction but no eShop order references it."; }
            else if ((kind is "capture" or "refund") && localAmount is not null && amount is not null && Math.Abs(amount.Value) != localAmount)
            { status = "AmountMismatch"; mismatches++; note = "Amounts differ between PayPal and eShop."; }
            else { status = "Matched"; matched++; }
            rows.Add(new ReconciliationRow(status, id, t.PaypalReferenceId, t.TransactionEventCode, t.TransactionStatus, amount, t.TransactionAmount?.CurrencyCode,
                date, orderId, kind, localId, localAmount, note));
        }

        int localOnly = 0;
        foreach (var p in payments.Where(p => !seen.ContainsKey(p.CaptureId!)))
        {
            localOnly++;
            rows.Add(new ReconciliationRow("LocalOnly", null, null, null, p.CaptureStatus, null, p.Currency, p.CapturedAt, p.OrderId, "capture", p.CaptureId, p.CapturedAmount,
                "eShop captured this payment but PayPal's transaction report does not list it (reports can lag by hours)."));
        }
        foreach (var r in refunds.Where(r => !seen.ContainsKey(r.PayPalRefundId)))
        {
            localOnly++;
            rows.Add(new ReconciliationRow("LocalOnly", null, null, null, r.Status, null, r.Currency, r.CreatedAt, r.OrderId, "refund", r.PayPalRefundId, r.Amount,
                "eShop refunded this payment but PayPal's transaction report does not list it (reports can lag by hours)."));
        }

        return new ReconciliationReport(from, to, seen.Count, matched, ppOnly, localOnly, mismatches, windows, pages, truncated,
            truncated ? "Stopped at the page ceiling; narrow the range." : "PayPal transaction reporting can lag live activity by up to 3 hours.", rows);
    }

    private async Task<PayPalServerSdk.Models.SearchResponse> SearchAsync(DateTimeOffset start, DateTimeOffset end, int page, CancellationToken ct)
    {
        static string F(DateTimeOffset d) => d.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        try
        {
            return await _client.TransactionSearch.SearchTransactions(new SearchTransactionsRequest
            {
                StartDate = F(start), EndDate = F(end), Page = page, PageSize = PageSize
            }, cancellationToken: ct);
        }
        catch (ApiException<RawError> ex)
        {
            var status = (int)ex.StatusCode;
            _log.LogWarning("PayPal SearchTransactions failed: HTTP {Status}", status);
            throw new PaymentException(status is 400 or 404 or 422 ? 400 : 502, $"PayPal transaction search failed (HTTP {status}): {Short(ex.Error.ReadAsString())}", "paypal_search_failed", ex, payPalStatus: status);
        }
        catch (ResponseDeserializationException ex)
        {
            throw new PaymentException(502, "PayPal transaction search returned a response that could not be read.", "paypal_search_failed", ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new PaymentException(502, "PayPal transaction search did not answer.", "paypal_unavailable", ex);
        }
        catch (AuthSchemeException ex)
        {
            throw new PaymentException(502, "The payment provider is unavailable (credentials not accepted).", "paypal_unavailable", ex);
        }
    }

    /// <summary>"eshop-order-{id}-{createdMs}-{attempt}" names a local order only when id and creation time both match.</summary>
    private static bool InvoiceMatchesLocalOrder(string invoice, Dictionary<int, long> orderDates, out int orderId)
    {
        orderId = 0;
        if (!invoice.StartsWith(Fmt.InvoicePrefix, StringComparison.Ordinal)) return false;
        var parts = invoice[Fmt.InvoicePrefix.Length..].Split('-');
        return parts.Length >= 2 && int.TryParse(parts[0], out orderId) && long.TryParse(parts[1], out var ms)
               && orderDates.TryGetValue(orderId, out var local) && local == ms;
    }

    private static string Short(string s) => s.Length <= 400 ? s : s[..400];
}

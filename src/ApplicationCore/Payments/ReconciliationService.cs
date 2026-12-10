using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Specifications;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public sealed record ReconciledTransaction(
    string? TransactionId,
    string? EventCode,
    string? Status,
    DateTimeOffset? InitiatedAt,
    decimal? Amount,
    string? Currency,
    decimal? Fee,
    string? InvoiceId,
    string? PayPalReferenceId,
    int? OrderId,
    string? MatchedAs,
    string? MatchedBy,
    decimal? ExpectedAmount,
    bool AmountMatches);

/// <param name="Kind">Authorization, Capture or Refund.</param>
public sealed record EShopPaymentEvent(int OrderId, string Kind, string PayPalId, decimal Amount, string Currency, DateTimeOffset At, string Status);

public sealed record ReconciliationReport(
    DateTimeOffset From,
    DateTimeOffset To,
    /// <summary>False when some PayPal page could not be read in full (see <see cref="Warnings"/>): the lists are then partial.</summary>
    bool IsComplete,
    IReadOnlyList<string> Warnings,
    DateTimeOffset? PayPalDataRefreshedAt,
    int PayPalTransactionCount,
    IReadOnlyList<ReconciledTransaction> Matched,
    /// <summary>Transactions PayPal recorded that no eShop order accounts for.</summary>
    IReadOnlyList<ReconciledTransaction> UnknownToEShop,
    /// <summary>Money movements eShop recorded in the range that PayPal's report does not (yet) contain.</summary>
    IReadOnlyList<EShopPaymentEvent> MissingFromPayPal);

/// <summary>
/// Lines PayPal's transaction records for a date range up against eShop's payments. Walks every window
/// (PayPal limits one search to a maximum range) and every page of each window.
/// </summary>
public class ReconciliationService
{
    public static readonly TimeSpan MaxRange = TimeSpan.FromDays(366);
    private const int MaxPagesPerWindow = 200;
    private static readonly Regex InvoicePattern = new("^ESHOP-(\\d+)-\\d+(-[0-9a-f]+)?$", RegexOptions.Compiled);

    private readonly IPaymentGateway _gateway;
    private readonly IReadRepository<Order> _orders;
    private readonly TimeProvider _time;
    private readonly IAppLogger<ReconciliationService> _logger;

    public ReconciliationService(IPaymentGateway gateway, IReadRepository<Order> orders, TimeProvider time, IAppLogger<ReconciliationService> logger)
    {
        _gateway = gateway;
        _orders = orders;
        _time = time;
        _logger = logger;
    }

    public async Task<ReconciliationReport> RunAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        if (to <= from)
            throw new PaymentValidationException("'to' must be later than 'from'.");
        var now = _time.GetUtcNow();
        if (from > now)
            throw new PaymentValidationException("'from' is in the future.");
        if (to > now) to = now;
        if (to - from > MaxRange)
            throw new PaymentValidationException($"The range may span at most {MaxRange.TotalDays:0} days; split it into several reports.");

        var warnings = new List<string>();
        var transactions = new List<GatewayTransaction>();
        DateTimeOffset? refreshedAt = null;
        var complete = true;

        for (var windowStart = from; windowStart < to;)
        {
            var windowEnd = windowStart + _gateway.MaxSearchWindow;
            if (windowEnd > to) windowEnd = to;

            var page = 1;
            while (true)
            {
                var result = await _gateway.SearchTransactionsAsync(windowStart, windowEnd, page, _gateway.MaxSearchPageSize, ct);
                transactions.AddRange(result.Transactions);
                if (result.LastRefreshedAt is { } r && (refreshedAt is null || r < refreshedAt)) refreshedAt = r;

                var more = result.TotalPages is { } totalPages
                    ? page < totalPages
                    : result.Transactions.Count >= _gateway.MaxSearchPageSize; // no page count: keep going while pages come back full
                if (!more) break;
                if (page >= MaxPagesPerWindow)
                {
                    complete = false;
                    warnings.Add($"Stopped after {MaxPagesPerWindow} pages for {windowStart:u} – {windowEnd:u}; that window is incomplete. Narrow the range.");
                    break;
                }
                page++;
            }
            windowStart = windowEnd;
        }

        if (refreshedAt is { } lastRefresh && lastRefresh < to)
        {
            warnings.Add($"PayPal's transaction data is only current up to {lastRefresh:u}; activity after that is not in PayPal's report yet.");
        }

        // De-duplicate (windows are contiguous, but PayPal may repeat a record on page boundaries).
        transactions = transactions
            .GroupBy(t => (t.TransactionId, t.EventCode, t.Amount))
            .Select(g => g.First())
            .ToList();

        var orders = await _orders.ListAsync(new OrdersWithPaymentsSpec(), ct);
        var known = BuildIndex(orders);
        var orderIds = orders.Select(o => o.Id).ToHashSet();

        var matched = new List<ReconciledTransaction>();
        var unknown = new List<ReconciledTransaction>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var t in transactions)
        {
            if (t.TransactionId is not null) seenIds.Add(t.TransactionId);
            var (entry, by) = Match(t, known);
            if (entry is not null)
            {
                var amountMatches = t.Amount is null || Math.Abs(t.Amount.Value) == entry.Amount;
                matched.Add(ToReport(t, entry.OrderId, entry.Kind, by, entry.Amount, amountMatches));
            }
            else
            {
                // Not one of eShop's recorded PayPal ids. If its invoice id / custom field names an eShop order,
                // say which, so the operator can see where it belongs — but it is still unaccounted for.
                var related = ParseOrderId(t);
                unknown.Add(ToReport(t, related is not null && orderIds.Contains(related.Value) ? related : null, null,
                    related is not null ? (t.InvoiceId is not null ? "InvoiceId" : "CustomField") : null, null));
            }
        }

        var missing = known.Values
            .Where(e => e.Kind is "Capture" or "Refund" && e.At >= from && e.At <= to && !seenIds.Contains(e.PayPalId))
            .OrderBy(e => e.At)
            .ToList();

        _logger.LogInformation("Reconciliation {From} - {To}: {Count} PayPal transactions, {Matched} matched, {Unknown} unknown to eShop, {Missing} missing from PayPal",
            from, to, transactions.Count, matched.Count, unknown.Count, missing.Count);

        return new ReconciliationReport(from, to, complete, warnings, refreshedAt, transactions.Count, matched, unknown, missing);
    }

    private static Dictionary<string, EShopPaymentEvent> BuildIndex(IEnumerable<Order> orders)
    {
        var index = new Dictionary<string, EShopPaymentEvent>(StringComparer.Ordinal);
        foreach (var order in orders)
        {
            var p = order.Payment!;
            var at = p.AuthorizedAt ?? p.CreatedAt;
            if (p.OriginalAuthorizationId is not null && p.OriginalAuthorizationId != p.AuthorizationId)
                index[p.OriginalAuthorizationId] = new(order.Id, "Authorization", p.OriginalAuthorizationId, p.Amount, p.Currency, at, "REAUTHORIZED");
            if (p.AuthorizationId is not null)
                index[p.AuthorizationId] = new(order.Id, "Authorization", p.AuthorizationId, p.Amount, p.Currency, at, p.AuthorizationStatus ?? p.Status.ToString());
            if (p.CaptureId is not null)
                index[p.CaptureId] = new(order.Id, "Capture", p.CaptureId, p.CapturedAmount ?? p.Amount, p.Currency, p.CapturedAt ?? p.UpdatedAt, p.CaptureStatus ?? p.Status.ToString());
            if (p.PayPalOrderId is not null)
                index[p.PayPalOrderId] = new(order.Id, "PayPalOrder", p.PayPalOrderId, p.Amount, p.Currency, p.CreatedAt, p.PayPalOrderStatus ?? string.Empty);
            foreach (var r in p.Refunds.Where(r => r.PayPalRefundId is not null && r.Status is RefundStatus.Completed or RefundStatus.Pending))
                index[r.PayPalRefundId!] = new(order.Id, "Refund", r.PayPalRefundId!, r.Amount, r.Currency, r.UpdatedAt, r.PayPalStatus ?? r.Status.ToString());
        }
        return index;
    }

    private static (EShopPaymentEvent? Entry, string? By) Match(GatewayTransaction t, Dictionary<string, EShopPaymentEvent> known)
    {
        if (t.TransactionId is not null && known.TryGetValue(t.TransactionId, out var byId)) return (byId, "TransactionId");
        if (t.PayPalReferenceId is not null && known.TryGetValue(t.PayPalReferenceId, out var byRef)
            && !(byRef.Kind == "Capture" && t.Amount < 0))
        {
            // e.g. an authorization record that references eShop's PayPal order. A refund referencing an eShop
            // capture is NOT matched this way: if eShop recorded the refund, its own id matched above.
            return (byRef, "PayPalReferenceId");
        }
        return (null, null);
    }

    private static int? ParseOrderId(GatewayTransaction t)
    {
        if (t.InvoiceId is not null)
        {
            var m = InvoicePattern.Match(t.InvoiceId);
            if (m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id)) return id;
        }
        if (t.CustomField is not null && int.TryParse(t.CustomField, NumberStyles.Integer, CultureInfo.InvariantCulture, out var custom)) return custom;
        return null;
    }

    private static ReconciledTransaction ToReport(GatewayTransaction t, int? orderId, string? kind, string? by, decimal? expected, bool amountMatches = true) =>
        new(t.TransactionId, t.EventCode, t.Status, t.InitiatedAt, t.Amount, t.Currency, t.Fee, t.InvoiceId, t.PayPalReferenceId,
            orderId, kind, by, expected, amountMatches);
}

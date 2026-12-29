using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Specifications;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

public sealed record ReconciledItem(string Kind, string? TransactionId, int? OrderId, decimal? Amount, string? Currency, DateTimeOffset? Date, string? EventCode);
public sealed record PayPalOnlyItem(string? TransactionId, string? ReferenceId, string? EventCode, DateTimeOffset? Date, decimal? Amount, string? Currency, string? Status, int? SuspectedOrderId);
public sealed record EshopOnlyItem(string Kind, int OrderId, string PayPalId, decimal Amount, string Currency, DateTimeOffset? Date);

public sealed class ReconciliationReport
{
    public DateTimeOffset From { get; init; }
    public DateTimeOffset To { get; init; }
    /// <summary>False when a safety cap stopped the walk: the lists below then do not cover the whole range.</summary>
    public bool Complete { get; init; }
    public string? IncompleteReason { get; init; }
    public int WindowsSearched { get; init; }
    public int PagesFetched { get; init; }
    public int PayPalTransactionCount { get; init; }
    public DateTimeOffset? PayPalLastRefreshed { get; init; }
    public string? Note { get; init; }
    public IReadOnlyList<ReconciledItem> Matched { get; init; } = Array.Empty<ReconciledItem>();
    /// <summary>PayPal has the transaction; eShop has no order/refund recording it.</summary>
    public IReadOnlyList<PayPalOnlyItem> PayPalOnly { get; init; } = Array.Empty<PayPalOnlyItem>();
    /// <summary>eShop recorded a capture/refund in the range; PayPal has no such transaction.</summary>
    public IReadOnlyList<EshopOnlyItem> EshopOnly { get; init; } = Array.Empty<EshopOnlyItem>();
}

/// <summary>Lines PayPal's own transaction record up against eShop's orders for a date range.</summary>
public class ReconciliationService
{
    private const int WindowDays = 30;      // PayPal allows at most 31 days per search
    private const int MaxWindows = 13;      // about a year per report
    private const int PageSize = 500;
    private const int MaxPagesPerWindow = 40;
    private const string CustomFieldPrefix = "eshop-order-";

    private readonly IPaymentGateway _gateway;
    private readonly IReadRepository<Order> _orders;

    public ReconciliationService(IPaymentGateway gateway, IReadRepository<Order> orders)
    {
        _gateway = gateway;
        _orders = orders;
    }

    public async Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        if (from > to) throw PaymentException.Invalid("'from' must not be after 'to'.");
        from = TrimToSeconds(from);
        to = TrimToSeconds(to);

        var windows = new List<(DateTimeOffset Start, DateTimeOffset End)>();
        for (var start = from; ; )
        {
            var end = start.AddDays(WindowDays) < to ? start.AddDays(WindowDays) : to;
            windows.Add((start, end));
            if (end >= to) break;
            start = end;
            if (windows.Count > MaxWindows)
                throw PaymentException.Invalid($"The range is too long: at most {MaxWindows * WindowDays} days per report.");
        }

        var transactions = new Dictionary<string, GatewayTransaction>();
        var extras = new List<GatewayTransaction>();
        var pages = 0;
        var complete = true;
        string? reason = null;
        DateTimeOffset? refreshed = null;

        try
        {
            foreach (var (start, end) in windows)
            {
                for (var page = 1; ; page++)
                {
                    var result = await _gateway.SearchTransactionsAsync(start, end, page, PageSize, ct);
                    pages++;
                    refreshed = result.LastRefreshed ?? refreshed;
                    foreach (var t in result.Transactions)
                    {
                        if (t.TransactionId == null) extras.Add(t);
                        else transactions[t.TransactionId] = t; // windows share a boundary instant: de-duplicate
                    }
                    if (page >= result.TotalPages) break;
                    if (page >= MaxPagesPerWindow)
                    {
                        complete = false;
                        reason = $"Window {start:u} - {end:u} has more than {MaxPagesPerWindow * PageSize} transactions; narrow the range.";
                        break;
                    }
                }
            }
        }
        catch (PaymentGatewayException ex)
        {
            throw PaymentErrors.From(ex);
        }

        var paypal = transactions.Values.Concat(extras).ToList();

        // eShop side: what we recorded in the range (exact), and what could explain any PayPal transaction (a day of slack).
        var inRange = await _orders.ListAsync(new OrdersWithMoneyMovementBetweenSpec(from, to), ct);
        var slack = await _orders.ListAsync(new OrdersWithMoneyMovementBetweenSpec(from.AddDays(-1), to.AddDays(1)), ct);

        var known = new Dictionary<string, (string Kind, Order Order)>();
        foreach (var o in slack)
        {
            if (o.Payment?.CaptureId != null) known[o.Payment.CaptureId] = ("capture", o);
            foreach (var r in o.Payment?.Refunds ?? Array.Empty<OrderRefund>())
                if (r.PayPalRefundId != null) known[r.PayPalRefundId] = ("refund", o);
        }

        var matched = new List<ReconciledItem>();
        var paypalOnly = new List<PayPalOnlyItem>();
        var seenIds = new HashSet<string>();
        foreach (var t in paypal)
        {
            if (t.TransactionId != null && known.TryGetValue(t.TransactionId, out var hit))
            {
                seenIds.Add(t.TransactionId);
                matched.Add(new ReconciledItem(hit.Kind, t.TransactionId, hit.Order.Id, t.Amount, t.Currency, t.Date, t.EventCode));
            }
            else
            {
                int? suspected = null;
                if (t.CustomField != null && t.CustomField.StartsWith(CustomFieldPrefix, StringComparison.Ordinal) &&
                    int.TryParse(t.CustomField[CustomFieldPrefix.Length..], out var id))
                    suspected = id;
                paypalOnly.Add(new PayPalOnlyItem(t.TransactionId, t.ReferenceId, t.EventCode, t.Date, t.Amount, t.Currency, t.Status, suspected));
            }
        }

        var eshopOnly = new List<EshopOnlyItem>();
        foreach (var o in inRange)
        {
            var p = o.Payment!;
            if (p.CaptureId != null && p.CapturedAt >= from && p.CapturedAt <= to && !seenIds.Contains(p.CaptureId))
                eshopOnly.Add(new EshopOnlyItem("capture", o.Id, p.CaptureId, p.CapturedAmount ?? 0m, p.Currency, p.CapturedAt));
            foreach (var r in p.Refunds)
                if (r.PayPalRefundId != null && r.CountsAgainstCapture() && r.CreatedAt >= from && r.CreatedAt <= to && !seenIds.Contains(r.PayPalRefundId))
                    eshopOnly.Add(new EshopOnlyItem("refund", o.Id, r.PayPalRefundId, r.Amount, p.Currency, r.CreatedAt));
        }

        return new ReconciliationReport
        {
            From = from,
            To = to,
            Complete = complete,
            IncompleteReason = reason,
            WindowsSearched = windows.Count,
            PagesFetched = pages,
            PayPalTransactionCount = paypal.Count,
            PayPalLastRefreshed = refreshed,
            Note = paypal.Count == 0
                ? "PayPal returned no transactions for this range. PayPal's reporting can lag live activity by up to 3 hours, so recent payments may not appear yet."
                : null,
            Matched = matched,
            PayPalOnly = paypal.Count == 0 ? Array.Empty<PayPalOnlyItem>() : paypalOnly,
            EshopOnly = eshopOnly,
        };
    }

    private static DateTimeOffset TrimToSeconds(DateTimeOffset value) =>
        new(value.Ticks - value.Ticks % TimeSpan.TicksPerSecond, value.Offset);
}

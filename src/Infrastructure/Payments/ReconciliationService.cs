using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.PayPal;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class ReconciliationService
{
    private const int PageSize = 500;
    private const int MaxPagesPerWindow = 1000;
    private readonly CatalogContext _db;
    private readonly IPayPalClient _payPal;
    private readonly ILogger<ReconciliationService> _logger;

    public ReconciliationService(CatalogContext db, IPayPalClient payPal, ILogger<ReconciliationService> logger)
    {
        _db = db;
        _payPal = payPal;
        _logger = logger;
    }

    public async Task<ReconciliationResult> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default)
    {
        if (from > to)
        {
            throw new PaymentValidationException("'from' must be earlier than or equal to 'to'.");
        }

        var fromUtc = from.ToUniversalTime();
        var toUtc = to.ToUniversalTime();
        var details = new List<PayPalTransactionDetail>();
        var pagesFetched = 0;

        var windowStart = fromUtc;
        while (windowStart <= toUtc)
        {
            var windowEnd = windowStart.AddDays(30);
            if (windowEnd > toUtc)
            {
                windowEnd = toUtc;
            }

            var page = 1;
            while (page <= MaxPagesPerWindow)
            {
                var response = await _payPal.SearchTransactionsAsync(
                    FormatPayPalDate(windowStart),
                    FormatPayPalDate(windowEnd),
                    page,
                    PageSize,
                    cancellationToken);
                pagesFetched++;
                var batch = response.TransactionDetails ?? new List<PayPalTransactionDetail>();
                details.AddRange(batch);

                if (response.TotalPages.HasValue)
                {
                    if (page >= response.TotalPages.Value)
                    {
                        break;
                    }
                }
                else if (batch.Count < PageSize)
                {
                    break;
                }

                page++;
            }

            if (windowEnd >= toUtc)
            {
                break;
            }

            windowStart = windowEnd.AddSeconds(1);
        }

        var allOrders = await _db.Orders
            .Include(o => o.OrderItems)
            .Include(o => o.Payment).ThenInclude(p => p!.Refunds)
            .ToListAsync(cancellationToken);

        var ordersById = allOrders.ToDictionary(o => o.Id);
        var orderByPayPalId = new Dictionary<string, Order>(StringComparer.Ordinal);
        var orderByInvoiceId = new Dictionary<string, Order>(StringComparer.Ordinal);
        var orderByCustomId = new Dictionary<string, Order>(StringComparer.Ordinal);
        foreach (var order in allOrders)
        {
            var payment = order.Payment;
            if (payment is null)
            {
                continue;
            }

            AddLookup(orderByPayPalId, payment.PayPalOrderId, order);
            AddLookup(orderByPayPalId, payment.AuthorizationId, order);
            AddLookup(orderByPayPalId, payment.CaptureId, order);
            AddLookup(orderByInvoiceId, payment.InvoiceId, order);
            AddLookup(orderByCustomId, payment.CustomId, order);
            foreach (var refund in payment.Refunds)
            {
                AddLookup(orderByPayPalId, refund.PayPalRefundId, order);
            }
        }

        var transactions = new List<ReconciliationTransaction>();
        foreach (var detail in details)
        {
            var info = detail.TransactionInfo;
            if (info is null)
            {
                continue;
            }

            Order? matchedOrder = null;
            string? matchedBy = null;

            if (!string.IsNullOrWhiteSpace(info.TransactionId) && orderByPayPalId.TryGetValue(info.TransactionId!, out var byTransactionId))
            {
                matchedOrder = byTransactionId;
                matchedBy = "transactionId";
            }
            else if (!string.IsNullOrWhiteSpace(info.PayPalReferenceId) && orderByPayPalId.TryGetValue(info.PayPalReferenceId!, out var byReferenceId))
            {
                matchedOrder = byReferenceId;
                matchedBy = "paypalReferenceId";
            }
            else if (!string.IsNullOrWhiteSpace(info.InvoiceId) && orderByInvoiceId.TryGetValue(info.InvoiceId!, out var byInvoiceId))
            {
                matchedOrder = byInvoiceId;
                matchedBy = "invoiceId";
            }
            else if (!string.IsNullOrWhiteSpace(info.CustomField) && orderByCustomId.TryGetValue(info.CustomField!, out var byCustomId))
            {
                matchedOrder = byCustomId;
                matchedBy = "customField";
            }
            else
            {
                var extractedOrderId = ExtractOrderId(info.CustomField, info.InvoiceId);
                if (extractedOrderId.HasValue && ordersById.TryGetValue(extractedOrderId.Value, out var byCustomOrInvoice))
                {
                    matchedOrder = byCustomOrInvoice;
                    matchedBy = !string.IsNullOrWhiteSpace(info.CustomField) ? "customField" : "invoiceId";
                }
            }

            var amount = ParseMoneyOrNull(info.TransactionAmount?.Value);
            bool? amountMatches = null;
            if (matchedOrder is not null && amount.HasValue)
            {
                var expected = NormalizeAmount(matchedOrder.Total());
                amountMatches = amount.Value == expected;
            }

            transactions.Add(new ReconciliationTransaction
            {
                TransactionId = info.TransactionId ?? string.Empty,
                PayPalReferenceId = info.PayPalReferenceId,
                PayPalReferenceIdType = info.PayPalReferenceIdType,
                TransactionEventCode = info.TransactionEventCode,
                TransactionStatus = info.TransactionStatus,
                Amount = amount,
                Currency = info.TransactionAmount?.CurrencyCode,
                FeeAmount = ParseMoneyOrNull(info.FeeAmount?.Value),
                FeeCurrency = info.FeeAmount?.CurrencyCode,
                TransactionInitiationDate = ParseDate(info.TransactionInitiationDate),
                TransactionUpdatedDate = ParseDate(info.TransactionUpdatedDate),
                CustomField = info.CustomField,
                InvoiceId = info.InvoiceId,
                InstrumentType = info.InstrumentType,
                MatchedOrderId = matchedOrder?.Id,
                MatchedBy = matchedBy,
                AmountMatches = amountMatches
            });
        }

        var transactionsByOrder = transactions
            .Where(t => t.MatchedOrderId.HasValue)
            .GroupBy(t => t.MatchedOrderId!.Value)
            .ToDictionary(g => g.Key, g => g.ToList());

        var ordersInRange = allOrders
            .Where(o => IsOrderInRange(o, fromUtc, toUtc))
            .OrderBy(o => o.OrderDate)
            .ThenBy(o => o.Id)
            .ToList();

        var orderResults = new List<ReconciliationOrder>();
        foreach (var order in ordersInRange)
        {
            var payment = order.Payment;
            var matchedTransactions = transactionsByOrder.TryGetValue(order.Id, out var matched) ? matched : new List<ReconciliationTransaction>();
            var hasPayPalActivity = payment is not null &&
                (!string.IsNullOrWhiteSpace(payment.PayPalOrderId) ||
                 !string.IsNullOrWhiteSpace(payment.AuthorizationId) ||
                 !string.IsNullOrWhiteSpace(payment.CaptureId) ||
                 payment.Status != PaymentStatus.AwaitingPayment ||
                 payment.Refunds.Count > 0);

            orderResults.Add(new ReconciliationOrder
            {
                OrderId = order.Id,
                BuyerId = order.BuyerId,
                Status = order.Status.ToString(),
                OrderDate = order.OrderDate,
                Total = NormalizeAmount(order.Total()),
                Currency = payment?.Currency,
                PaymentStatus = payment?.Status.ToString(),
                PayPalOrderId = payment?.PayPalOrderId,
                AuthorizationId = payment?.AuthorizationId,
                AuthorizationStatus = payment?.AuthorizationStatus,
                CaptureId = payment?.CaptureId,
                CaptureStatus = payment?.CaptureStatus,
                CapturedAmount = payment?.CapturedAmount,
                PayPalFee = payment?.PayPalFee,
                NetAmount = payment?.NetAmount,
                HasPayPalActivity = hasPayPalActivity,
                Matched = matchedTransactions.Count > 0,
                MatchedTransactionIds = matchedTransactions.Select(t => t.TransactionId).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().ToList(),
                Refunds = payment?.Refunds.Select(r => new ReconciliationRefund
                {
                    RefundId = r.PayPalRefundId,
                    Amount = r.Amount,
                    Currency = r.Currency,
                    Status = r.Status,
                    CreatedAt = r.CreatedAt
                }).ToList() ?? new List<ReconciliationRefund>()
            });
        }

        var unmatchedPayPal = transactions.Where(t => !t.MatchedOrderId.HasValue).ToList();
        var unmatchedOrders = orderResults.Where(o => o.HasPayPalActivity && !o.Matched).ToList();

        _logger.LogInformation("Reconciliation for {From} to {To}: {PayPalCount} PayPal transactions, {OrderCount} orders, {UnmatchedPayPal} unmatched PayPal, {UnmatchedOrders} unmatched orders, {Pages} pages",
            fromUtc, toUtc, transactions.Count, orderResults.Count, unmatchedPayPal.Count, unmatchedOrders.Count, pagesFetched);

        return new ReconciliationResult
        {
            From = fromUtc,
            To = toUtc,
            Transactions = transactions,
            PayPalTransactions = transactions.ToList(),
            Orders = orderResults,
            UnmatchedPayPalTransactions = unmatchedPayPal,
            PayPalOnly = unmatchedPayPal.ToList(),
            UnmatchedOrders = unmatchedOrders,
            EshopOnly = unmatchedOrders.ToList(),
            Summary = new ReconciliationSummary
            {
                PayPalTransactionCount = transactions.Count,
                OrderCount = orderResults.Count,
                MatchedTransactionCount = transactions.Count(t => t.MatchedOrderId.HasValue),
                UnmatchedPayPalTransactionCount = unmatchedPayPal.Count,
                UnmatchedOrderCount = unmatchedOrders.Count,
                PagesFetched = pagesFetched
            }
        };
    }

    private static void AddLookup(Dictionary<string, Order> lookup, string? key, Order order)
    {
        if (!string.IsNullOrWhiteSpace(key) && !lookup.ContainsKey(key!))
        {
            lookup[key!] = order;
        }
    }

    private static bool IsOrderInRange(Order order, DateTimeOffset from, DateTimeOffset to)
    {
        if (order.OrderDate >= from && order.OrderDate <= to)
        {
            return true;
        }

        var payment = order.Payment;
        if (payment is null)
        {
            return false;
        }

        return InRange(payment.AuthorizedAt, from, to) ||
               InRange(payment.CapturedAt, from, to) ||
               InRange(payment.VoidedAt, from, to) ||
               payment.Refunds.Any(r => InRange(r.CreatedAt, from, to));
    }

    private static bool InRange(DateTimeOffset? value, DateTimeOffset from, DateTimeOffset to)
        => value.HasValue && value.Value >= from && value.Value <= to;

    private static int? ExtractOrderId(string? customField, string? invoiceId)
    {
        foreach (var raw in new[] { customField, invoiceId })
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var value = raw!.Trim();
            if (int.TryParse(value, out var direct))
            {
                return direct;
            }

            var match = Regex.Match(value, @"ESHOP-(?:ORDER-|INV-)?(\d+)(?:$|[^0-9])", RegexOptions.IgnoreCase);
            if (match.Success && int.TryParse(match.Groups[1].Value, out var parsed))
            {
                return parsed;
            }

            match = Regex.Match(value, @"ORDER-(\d+)(?:$|[^0-9])", RegexOptions.IgnoreCase);
            if (match.Success && int.TryParse(match.Groups[1].Value, out parsed))
            {
                return parsed;
            }
        }

        return null;
    }

    private static string FormatPayPalDate(DateTimeOffset value)
        => value.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

    private static decimal NormalizeAmount(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);

    private static decimal? ParseMoneyOrNull(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value) &&
            decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
        {
            return NormalizeAmount(parsed);
        }
        return null;
    }

    private static DateTimeOffset? ParseDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
        {
            return parsed;
        }
        return null;
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class ReconciliationService : IReconciliationService
{
    private static readonly TimeSpan MaximumPayPalRange = TimeSpan.FromDays(31);
    private const int PageSize = 100;
    private const int MaximumPages = 10000;

    private readonly CatalogContext _db;
    private readonly IPayPalClient _payPal;
    private readonly ILogger<ReconciliationService> _logger;

    public ReconciliationService(CatalogContext db, IPayPalClient payPal, ILogger<ReconciliationService> logger)
    {
        _db = db;
        _payPal = payPal;
        _logger = logger;
    }

    public async Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from, DateTimeOffset to,
        CancellationToken cancellationToken = default)
    {
        if (from > to)
        {
            throw new PaymentOperationException(400, "INVALID_DATE_RANGE",
                "The reconciliation 'from' date must be on or before the 'to' date.");
        }

        var transactions = await FetchAllTransactionsAsync(from, to, cancellationToken);
        var orders = await _db.Orders.ToListAsync(cancellationToken);
        var payments = await _db.Payments.Include(p => p.Refunds).ToListAsync(cancellationToken);
        var paymentByOrderId = payments.GroupBy(p => p.OrderId).ToDictionary(g => g.Key, g => g.First());

        var report = new ReconciliationReport
        {
            From = from,
            To = to
        };

        var matchedOrderIds = new HashSet<int>();

        foreach (var transaction in transactions)
        {
            var match = MatchTransaction(transaction, orders, payments);
            var view = ToView(transaction, match);
            report.PayPalTransactions.Add(view);
            if (match is not null)
            {
                matchedOrderIds.Add(match.OrderId);
            }
            else
            {
                report.UnmatchedPayPalTransactions.Add(view);
            }
        }

        foreach (var order in orders
                     .Where(o => o.OrderDate >= from && o.OrderDate <= to)
                     .OrderBy(o => o.Id))
        {
            if (matchedOrderIds.Contains(order.Id))
            {
                continue;
            }

            var payment = paymentByOrderId.GetValueOrDefault(order.Id);
            report.UnmatchedEshopOrders.Add(new UnmatchedOrderView
            {
                OrderId = order.Id,
                BuyerId = order.BuyerId,
                OrderDate = order.OrderDate,
                PaymentStatus = (payment?.Status ?? order.PaymentStatus).ToString(),
                Total = payment?.Amount ?? order.Total(),
                Currency = payment?.Currency ?? string.Empty,
                PayPalOrderId = payment?.PayPalOrderId,
                AuthorizationId = payment?.AuthorizationId,
                CaptureId = payment?.CaptureId,
                Reason = "No matching PayPal transaction was returned for this order in the requested date range."
            });
        }

        report.UnmatchedOrders = report.UnmatchedEshopOrders;
        report.TotalPayPalTransactions = report.PayPalTransactions.Count;
        report.TotalMatched = report.PayPalTransactions.Count(t => t.Matched);
        report.TotalUnmatchedPayPal = report.UnmatchedPayPalTransactions.Count;
        report.TotalUnmatchedEshopOrders = report.UnmatchedEshopOrders.Count;

        return report;
    }

    private async Task<List<PayPalTransaction>> FetchAllTransactionsAsync(DateTimeOffset from, DateTimeOffset to,
        CancellationToken cancellationToken)
    {
        var allTransactions = new List<PayPalTransaction>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        var chunkStart = from;
        while (true)
        {
            var chunkEnd = to - chunkStart <= MaximumPayPalRange ? to : chunkStart + MaximumPayPalRange;

            var page = 1;
            var keepGoing = true;
            while (keepGoing)
            {
                var result = await _payPal.GetTransactionsPageAsync(chunkStart, chunkEnd, page, PageSize, cancellationToken);
                var newTransactions = 0;
                foreach (var transaction in result.Transactions)
                {
                    var key = string.Join("|",
                        transaction.TransactionId,
                        transaction.PayPalReferenceId,
                        transaction.EventCode,
                        transaction.Status,
                        transaction.InitiationDate,
                        transaction.Amount?.ToString(CultureInfo.InvariantCulture),
                        transaction.Currency);
                    if (seen.Add(key))
                    {
                        allTransactions.Add(transaction);
                        newTransactions++;
                    }
                }

                if (result.TotalPages > 0)
                {
                    keepGoing = page < result.TotalPages;
                }
                else
                {
                    keepGoing = result.HasNextPage && result.Transactions.Count > 0 && newTransactions > 0;
                }

                page++;
                if (page > MaximumPages)
                {
                    throw new PayPalException(502, "PAGINATION_LIMIT",
                        "PayPal transaction search returned too many pages to reconcile.");
                }
            }

            if (chunkEnd >= to)
            {
                break;
            }

            chunkStart = chunkEnd;
        }

        return allTransactions;
    }

    private sealed record TransactionMatch(int OrderId, string Reason);

    private static TransactionMatch? MatchTransaction(PayPalTransaction transaction, List<Order> orders,
        List<Payment> payments)
    {
        var orderIds = orders.Select(o => o.Id).ToHashSet();

        foreach (var candidate in new[] { transaction.CustomId, transaction.InvoiceId })
        {
            if (TryParseOrderId(candidate, out var orderId) && orderIds.Contains(orderId))
            {
                return new TransactionMatch(orderId, "custom_id");
            }
        }

        foreach (var payment in payments)
        {
            if (!string.IsNullOrWhiteSpace(transaction.PayPalReferenceId) &&
                (string.Equals(transaction.PayPalReferenceId, payment.PayPalOrderId, StringComparison.Ordinal) ||
                 string.Equals(transaction.PayPalReferenceId, payment.AuthorizationId, StringComparison.Ordinal) ||
                 string.Equals(transaction.PayPalReferenceId, payment.CaptureId, StringComparison.Ordinal) ||
                 payment.Refunds.Any(r => string.Equals(r.PayPalRefundId, transaction.PayPalReferenceId, StringComparison.Ordinal))))
            {
                return new TransactionMatch(payment.OrderId, "paypal_reference_id");
            }

            if (!string.IsNullOrWhiteSpace(transaction.TransactionId) &&
                (string.Equals(transaction.TransactionId, payment.CaptureId, StringComparison.Ordinal) ||
                 string.Equals(transaction.TransactionId, payment.PayPalOrderId, StringComparison.Ordinal) ||
                 payment.Refunds.Any(r => string.Equals(r.PayPalRefundId, transaction.TransactionId, StringComparison.Ordinal))))
            {
                return new TransactionMatch(payment.OrderId, "transaction_id");
            }
        }

        return null;
    }

    private static bool TryParseOrderId(string? value, out int orderId)
    {
        orderId = 0;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out orderId))
        {
            return true;
        }

        var prefixIndex = trimmed.LastIndexOf('-');
        if (prefixIndex >= 0 && prefixIndex < trimmed.Length - 1 &&
            int.TryParse(trimmed[(prefixIndex + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out orderId))
        {
            return true;
        }

        return false;
    }

    private static PayPalTransactionView ToView(PayPalTransaction transaction, TransactionMatch? match)
    {
        return new PayPalTransactionView
        {
            TransactionId = transaction.TransactionId,
            PayPalReferenceId = transaction.PayPalReferenceId,
            PayPalReferenceIdType = transaction.PayPalReferenceIdType,
            EventCode = transaction.EventCode,
            InitiationDate = transaction.InitiationDate,
            UpdatedDate = transaction.UpdatedDate,
            Status = transaction.Status,
            Amount = transaction.Amount,
            Currency = transaction.Currency,
            FeeAmount = transaction.FeeAmount,
            InvoiceId = transaction.InvoiceId,
            CustomId = transaction.CustomId,
            InstrumentType = transaction.InstrumentType,
            InstrumentSubType = transaction.InstrumentSubType,
            PayerEmail = transaction.PayerEmail,
            TransactionNote = transaction.TransactionNote,
            TransactionSubject = transaction.TransactionSubject,
            MatchedOrderId = match?.OrderId,
            Matched = match is not null,
            MatchReason = match?.Reason
        };
    }
}

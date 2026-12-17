using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public sealed class ReconciliationService
{
    private const int MaxPagesPerChunk = 1000;
    private const int MaxChunks = 500;
    private const int PageSize = 500;
    private static readonly TimeSpan ChunkLength = TimeSpan.FromDays(30);

    private readonly CatalogContext _db;
    private readonly PayPalPaymentGateway _gateway;

    public ReconciliationService(CatalogContext db, PayPalPaymentGateway gateway)
    {
        _db = db;
        _gateway = gateway;
    }

    public async Task<ReconciliationResponse> ReconcileAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken)
    {
        if (from > to)
        {
            throw PaymentApiException.BadRequest("'from' must be earlier than or equal to 'to'.");
        }

        var transactions = new List<PayPalTransactionRecord>();
        var seenTransactionKeys = new HashSet<string>(StringComparer.Ordinal);
        var pagesFetched = 0;
        var totalPagesObserved = 0;
        var isTruncated = false;
        var chunksProcessed = 0;

        var cursor = from;
        while (cursor <= to)
        {
            if (++chunksProcessed > MaxChunks)
            {
                isTruncated = true;
                break;
            }

            var chunkEnd = cursor.Add(ChunkLength);
            if (chunkEnd > to)
            {
                chunkEnd = to;
            }

            var page = 1;
            while (true)
            {
                if (page > MaxPagesPerChunk)
                {
                    isTruncated = true;
                    break;
                }

                var pageResult = await _gateway.SearchTransactionsAsync(cursor, chunkEnd, page, PageSize, cancellationToken);
                pagesFetched++;
                if (pageResult.TotalPages.HasValue)
                {
                    totalPagesObserved += pageResult.TotalPages.Value;
                }

                foreach (var transaction in pageResult.Transactions)
                {
                    var key = $"{transaction.TransactionId}|{transaction.EventCode}|{transaction.InitiationDate:O}|{transaction.Amount}|{transaction.Status}";
                    if (seenTransactionKeys.Add(key))
                    {
                        transactions.Add(transaction);
                    }
                }

                if (pageResult.Transactions.Count == 0)
                {
                    break;
                }

                if (pageResult.TotalPages.HasValue)
                {
                    if (page >= pageResult.TotalPages.Value)
                    {
                        break;
                    }
                }
                else if (pageResult.TotalItems.HasValue)
                {
                    if (transactions.Count >= pageResult.TotalItems.Value)
                    {
                        break;
                    }
                }
                else if (pageResult.Transactions.Count < PageSize)
                {
                    break;
                }

                page++;
            }

            if (isTruncated)
            {
                break;
            }

            if (chunkEnd >= to)
            {
                break;
            }

            cursor = chunkEnd;
        }

        var allOrders = await _db.Orders
            .Include(o => o.OrderItems)
                .ThenInclude(i => i.ItemOrdered)
            .ToListAsync(cancellationToken);
        var allRefunds = await _db.OrderRefunds.ToListAsync(cancellationToken);
        var refundsByOrder = allRefunds.GroupBy(r => r.OrderId).ToDictionary(g => g.Key, g => g.ToList());

        var ordersInRange = allOrders
            .Where(o => IsInRange(o, refundsByOrder.TryGetValue(o.Id, out var refunds) ? refunds : null, from, to))
            .OrderBy(o => o.OrderDate)
            .ToList();

        var matched = new List<ReconciliationMatchResponse>();
        var paypalOnly = new List<PayPalTransactionResponse>();
        var matchedOrderIds = new HashSet<int>();
        var matchedTransactionIndices = new HashSet<int>();

        for (var index = 0; index < transactions.Count; index++)
        {
            var transaction = transactions[index];
            var orderMatch = FindMatchingOrder(transaction, ordersInRange, refundsByOrder);
            if (orderMatch is not { } match)
            {
                paypalOnly.Add(MapTransaction(transaction));
                continue;
            }

            matchedOrderIds.Add(match.Order.Id);
            matched.Add(new ReconciliationMatchResponse
            {
                OrderId = match.Order.Id,
                TransactionId = transaction.TransactionId,
                ReferenceId = transaction.ReferenceId,
                EventCode = transaction.EventCode,
                Amount = transaction.Amount,
                Currency = transaction.Currency,
                MatchBasis = match.Basis
            });
        }

        var eshopOnly = ordersInRange
            .Where(o => !matchedOrderIds.Contains(o.Id))
            .Select(o => MapOrder(o, refundsByOrder.TryGetValue(o.Id, out var refunds) ? refunds : new List<OrderRefund>()))
            .ToList();

        return new ReconciliationResponse
        {
            From = from,
            To = to,
            PayPalTransactions = transactions.Select(MapTransaction).ToList(),
            EshopOrders = ordersInRange
                .Select(o => MapOrder(o, refundsByOrder.TryGetValue(o.Id, out var refunds) ? refunds : new List<OrderRefund>()))
                .ToList(),
            Matched = matched,
            PayPalOnly = paypalOnly,
            EshopOnly = eshopOnly,
            Summary = new ReconciliationSummaryResponse
            {
                PayPalTransactionCount = transactions.Count,
                EshopOrderCount = ordersInRange.Count,
                MatchedCount = matched.Count,
                PayPalOnlyCount = paypalOnly.Count,
                EshopOnlyCount = eshopOnly.Count
            },
            IsTruncated = isTruncated,
            PagesFetched = pagesFetched,
            TotalPages = totalPagesObserved > 0 ? totalPagesObserved : null
        };
    }

    private static bool IsInRange(Order order, List<OrderRefund>? refunds, DateTimeOffset from, DateTimeOffset to)
    {
        if (InRange(order.OrderDate, from, to)
            || InRange(order.AuthorizedAt, from, to)
            || InRange(order.CapturedAt, from, to)
            || InRange(order.CancelledAt, from, to))
        {
            return true;
        }

        return refunds is not null && refunds.Any(r => InRange(r.CreatedAt, from, to));
    }

    private static bool InRange(DateTimeOffset? value, DateTimeOffset from, DateTimeOffset to)
    {
        return value.HasValue && value.Value >= from && value.Value <= to;
    }

    private static (Order Order, string Basis)? FindMatchingOrder(
        PayPalTransactionRecord transaction,
        List<Order> orders,
        Dictionary<int, List<OrderRefund>> refundsByOrder)
    {
        foreach (var order in orders)
        {
            var refunds = refundsByOrder.TryGetValue(order.Id, out var orderRefunds) ? orderRefunds : new List<OrderRefund>();
            var invoiceRef = order.PaymentReference;
            var legacyInvoiceRef = $"ESHOP-{order.Id}";

            if (string.Equals(transaction.InvoiceId, invoiceRef, StringComparison.OrdinalIgnoreCase)
                || string.Equals(transaction.CustomField, invoiceRef, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrWhiteSpace(transaction.InvoiceId)
                    && transaction.InvoiceId.StartsWith(invoiceRef + "-R-", StringComparison.OrdinalIgnoreCase))
                || string.Equals(transaction.InvoiceId, legacyInvoiceRef, StringComparison.OrdinalIgnoreCase)
                || string.Equals(transaction.CustomField, legacyInvoiceRef, StringComparison.OrdinalIgnoreCase))
            {
                return (order, "invoice_id");
            }

            var ids = new List<string?>
            {
                order.PayPalOrderId,
                order.AuthorizationId,
                order.CaptureId
            };
            ids.AddRange(refunds.Select(r => r.PayPalRefundId));

            if (!string.IsNullOrWhiteSpace(transaction.TransactionId)
                && ids.Any(id => !string.IsNullOrWhiteSpace(id) && string.Equals(id, transaction.TransactionId, StringComparison.OrdinalIgnoreCase)))
            {
                return (order, "paypal_id");
            }

            if (!string.IsNullOrWhiteSpace(transaction.ReferenceId)
                && ids.Any(id => !string.IsNullOrWhiteSpace(id) && string.Equals(id, transaction.ReferenceId, StringComparison.OrdinalIgnoreCase)))
            {
                return (order, "reference_id");
            }
        }

        return null;
    }

    private static PayPalTransactionResponse MapTransaction(PayPalTransactionRecord transaction)
    {
        return new PayPalTransactionResponse
        {
            TransactionId = transaction.TransactionId,
            ReferenceId = transaction.ReferenceId,
            ReferenceIdType = transaction.ReferenceIdType,
            EventCode = transaction.EventCode,
            Status = transaction.Status,
            InitiationDate = transaction.InitiationDate,
            Amount = transaction.Amount,
            Currency = transaction.Currency,
            Fee = transaction.Fee,
            InvoiceId = transaction.InvoiceId,
            CustomField = transaction.CustomField,
            InstrumentType = transaction.InstrumentType,
            InstrumentSubType = transaction.InstrumentSubType
        };
    }

    private static ReconciliationOrderResponse MapOrder(Order order, List<OrderRefund> refunds)
    {
        return new ReconciliationOrderResponse
        {
            OrderId = order.Id,
            BuyerId = order.BuyerId,
            OrderDate = order.OrderDate,
            PaymentStatus = order.PaymentStatus.ToString(),
            Total = decimal.Round(order.Total(), 2, MidpointRounding.AwayFromZero),
            Currency = order.PaymentCurrency ?? string.Empty,
            PayPalOrderId = order.PayPalOrderId,
            AuthorizationId = order.AuthorizationId,
            CaptureId = order.CaptureId,
            CapturedAmount = order.CapturedAmount,
            RefundedAmount = order.RefundedAmount,
            Refunds = refunds.Select(r => new RefundResponse
            {
                RefundId = r.PayPalRefundId,
                OrderId = r.OrderId,
                Amount = r.Amount,
                Currency = r.Currency,
                Status = r.Status,
                IdempotencyKey = r.IdempotencyKey,
                Reason = r.Reason,
                CreatedAt = r.CreatedAt
            }).ToList()
        };
    }
}

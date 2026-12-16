using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.Infrastructure.Services.Payments;

public class ReconciliationService : IReconciliationService
{
    private readonly CatalogContext _context;
    private readonly IPayPalClient _payPal;

    public ReconciliationService(CatalogContext context, IPayPalClient payPal)
    {
        _context = context;
        _payPal = payPal;
    }

    public async Task<ReconciliationResult> GetReportAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default)
    {
        if (to < from)
        {
            throw new PaymentOperationException(400, "INVALID_DATE_RANGE", "The 'to' date-time must be on or after the 'from' date-time.");
        }

        IReadOnlyList<PayPalTransaction> transactions;
        try
        {
            transactions = await _payPal.SearchTransactionsAsync(from, to, cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            var detail = string.IsNullOrWhiteSpace(ex.CombinedDetail) ? string.Empty : $" ({ex.CombinedDetail})";
            var debug = string.IsNullOrWhiteSpace(ex.DebugId) ? string.Empty : $" [debug_id {ex.DebugId}]";
            throw new PaymentOperationException(
                502,
                "PAYPAL_ERROR",
                $"PayPal could not list transactions for reconciliation: {ex.ErrorName}: {ex.Message}{detail}{debug}");
        }

        var orders = await _context.Orders
            .Include(o => o.OrderItems)
            .ThenInclude(i => i.ItemOrdered)
            .Include(o => o.Refunds)
            .ToListAsync(cancellationToken);

        var result = new ReconciliationResult
        {
            From = from,
            To = to,
            PayPalTransactions = transactions.ToList()
        };

        var matchedOrderIds = new HashSet<int>();

        foreach (var transaction in transactions)
        {
            var order = orders.FirstOrDefault(o => Matches(o, transaction));
            if (order is null)
            {
                result.UnmatchedPayPalTransactions.Add(transaction);
                continue;
            }

            matchedOrderIds.Add(order.Id);
            result.Matched.Add(new ReconciliationMatch
            {
                OrderId = order.Id,
                PaymentStatus = order.PaymentStatus.ToString(),
                PayPalTransaction = transaction
            });
        }

        foreach (var order in orders)
        {
            if (!HasPayPalActivity(order))
            {
                continue;
            }
            if (!IsInRange(order, from, to))
            {
                continue;
            }
            if (matchedOrderIds.Contains(order.Id))
            {
                continue;
            }

            result.UnmatchedOrders.Add(new ReconciliationOrder
            {
                OrderId = order.Id,
                PaymentStatus = order.PaymentStatus.ToString(),
                Total = order.Total(),
                Currency = order.Currency,
                OrderDate = order.OrderDate,
                PayPalOrderId = order.PayPalOrderId,
                AuthorizationId = order.AuthorizationId,
                CaptureId = order.CaptureId,
                RefundedAmount = order.RefundedAmount
            });
        }

        return result;
    }

    private static bool Matches(Order order, PayPalTransaction transaction)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(order.PayPalOrderId))
        {
            ids.Add(order.PayPalOrderId!);
        }
        if (!string.IsNullOrWhiteSpace(order.AuthorizationId))
        {
            ids.Add(order.AuthorizationId!);
        }
        if (!string.IsNullOrWhiteSpace(order.CaptureId))
        {
            ids.Add(order.CaptureId!);
        }
        foreach (var refund in order.Refunds)
        {
            if (!string.IsNullOrWhiteSpace(refund.PayPalRefundId))
            {
                ids.Add(refund.PayPalRefundId);
            }
        }

        if (!string.IsNullOrWhiteSpace(transaction.TransactionId) && ids.Contains(transaction.TransactionId))
        {
            return true;
        }
        if (!string.IsNullOrWhiteSpace(transaction.PayPalReferenceId) && ids.Contains(transaction.PayPalReferenceId!))
        {
            return true;
        }

        var invoiceId = transaction.InvoiceId?.Trim();
        var customField = transaction.CustomField?.Trim();
        if (!string.IsNullOrWhiteSpace(order.InvoiceId))
        {
            if (!string.IsNullOrWhiteSpace(invoiceId)
                && string.Equals(invoiceId, order.InvoiceId, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (!string.IsNullOrWhiteSpace(customField)
                && string.Equals(customField, order.InvoiceId, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return false;
        }

        if (!string.IsNullOrWhiteSpace(invoiceId)
            && string.Equals(invoiceId, $"ESHOP-{order.Id}", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(customField)
            && string.Equals(customField, $"ESHOP-ORDER-{order.Id}", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static bool HasPayPalActivity(Order order)
    {
        return !string.IsNullOrWhiteSpace(order.PayPalOrderId)
            || !string.IsNullOrWhiteSpace(order.AuthorizationId)
            || !string.IsNullOrWhiteSpace(order.CaptureId)
            || order.PaymentStatus != OrderPaymentStatus.AwaitingPayment;
    }

    private static bool IsInRange(Order order, DateTimeOffset from, DateTimeOffset to)
    {
        var timestamps = new List<DateTimeOffset?> 
        {
            order.OrderDate,
            order.PaymentAuthorizedAt,
            order.CapturedAt,
            order.FulfilledAt,
            order.CancelledAt
        };
        foreach (var refund in order.Refunds)
        {
            timestamps.Add(refund.CreatedAt);
        }

        return timestamps.Any(t => t.HasValue && t.Value >= from && t.Value <= to);
    }
}

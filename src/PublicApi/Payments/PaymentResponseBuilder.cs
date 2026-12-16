using System.Collections.Generic;
using System.Linq;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Models;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public static class PaymentResponseBuilder
{
    public static object Order(Order order)
    {
        var total = decimal.Round(order.Total(), 2, System.MidpointRounding.AwayFromZero);
        var captured = decimal.Round(
            order.CapturedAmount ?? total,
            2,
            System.MidpointRounding.AwayFromZero);
        var remaining = decimal.Round(captured - order.RefundedAmount, 2, System.MidpointRounding.AwayFromZero);
        if (remaining < 0) remaining = 0;

        return new
        {
            orderId = order.Id,
            id = order.Id,
            status = order.Status,
            paymentStatus = order.PaymentStatus,
            paymentState = order.PaymentStatus,
            total,
            amount = total,
            currency = order.Currency,
            orderDate = order.OrderDate,
            invoiceId = order.InvoiceId,
            paypalOrderId = order.PayPalOrderId,
            authorizationId = order.AuthorizationId,
            authorizationStatus = order.AuthorizationStatus,
            authorizationExpiresAt = order.AuthorizationExpiresAt,
            captureId = order.CaptureId,
            captureStatus = order.CaptureStatus,
            capturedAmount = order.CapturedAmount,
            paypalFee = order.PayPalFee,
            fee = order.PayPalFee,
            netAmount = order.NetAmount,
            netProceeds = order.NetAmount,
            refundedAmount = order.RefundedAmount,
            remainingRefundable = remaining,
            savedPaymentMethodId = order.SavedPaymentMethodId,
            paidAt = order.PaidAt,
            fulfilledAt = order.FulfilledAt,
            cancelledAt = order.CancelledAt,
            items = order.OrderItems.Select(item => new
            {
                catalogItemId = item.ItemOrdered.CatalogItemId,
                productName = item.ItemOrdered.ProductName,
                pictureUri = item.ItemOrdered.PictureUri,
                unitPrice = item.UnitPrice,
                quantity = item.Units,
                units = item.Units,
                total = item.UnitPrice * item.Units
            }).ToList()
        };
    }

    public static object PaymentMethod(PaymentMethod paymentMethod)
    {
        return new
        {
            paymentMethodId = paymentMethod.Id,
            id = paymentMethod.Id,
            brand = paymentMethod.Brand,
            last4 = paymentMethod.Last4,
            lastDigits = paymentMethod.Last4,
            expiry = paymentMethod.Expiry,
            name = paymentMethod.CardHolderName,
            cardHolderName = paymentMethod.CardHolderName,
            alias = paymentMethod.Alias,
            provider = paymentMethod.Provider,
            createdAt = paymentMethod.CreatedAt
        };
    }

    public static object Refund(RefundOperationResult result)
    {
        return new
        {
            orderId = result.OrderId,
            refundId = result.RefundId,
            id = result.RefundId,
            idempotencyKey = result.IdempotencyKey,
            amount = result.Amount,
            currency = result.Currency,
            status = result.Status,
            refundedAmount = result.RefundedAmount,
            remainingRefundable = result.RemainingRefundable,
            paymentStatus = result.PaymentStatus,
            paypalFee = result.PayPalFee,
            netAmount = result.NetAmount,
            idempotentReplay = result.IdempotentReplay
        };
    }

    public static object Reconciliation(ReconciliationReport report)
    {
        var transactions = report.PayPalTransactions.Select(t => new
        {
            transactionId = t.TransactionId,
            transactionStatus = t.TransactionStatus,
            transactionEventCode = t.TransactionEventCode,
            transactionAmount = t.TransactionAmount,
            currency = t.Currency,
            feeAmount = t.FeeAmount,
            transactionInitiationDate = t.TransactionInitiationDate,
            transactionUpdatedDate = t.TransactionUpdatedDate,
            paypalReferenceId = t.PayPalReferenceId,
            paypalReferenceIdType = t.PayPalReferenceIdType,
            invoiceId = t.InvoiceId,
            customField = t.CustomField,
            matchedOrderId = t.MatchedOrderId,
            matched = t.Matched,
            matchStatus = t.MatchStatus
        }).ToList();

        var orders = report.EshopOrders.Select(o => new
        {
            orderId = o.OrderId,
            status = o.Status,
            paymentStatus = o.PaymentStatus,
            total = o.Total,
            currency = o.Currency,
            orderDate = o.OrderDate,
            paypalOrderId = o.PayPalOrderId,
            authorizationId = o.AuthorizationId,
            captureId = o.CaptureId,
            invoiceId = o.InvoiceId,
            refundIds = o.RefundIds,
            matchedTransactionIds = o.MatchedTransactionIds,
            matched = o.Matched,
            matchStatus = o.MatchStatus
        }).ToList();

        var paypalOnly = transactions.Where(t => !t.matched).ToList();
        var eshopOnly = orders.Where(o => !o.matched).ToList();

        return new
        {
            from = report.From,
            to = report.To,
            paypalTransactions = transactions,
            transactions,
            eshopOrders = orders,
            orders,
            paypalOnlyTransactions = paypalOnly,
            paypalOnly = paypalOnly,
            unmatchedPaypalTransactions = paypalOnly,
            eshopOnlyOrders = eshopOnly,
            eshopOnly = eshopOnly,
            unmatchedOrders = eshopOnly,
            mismatches = new
            {
                paypalOnlyTransactions = paypalOnly,
                eshopOnlyOrders = eshopOnly
            },
            summary = new
            {
                paypalTransactionCount = report.PayPalTransactionCount,
                eshopOrderCount = report.EshopOrderCount,
                matchedCount = report.MatchedCount,
                paypalOnlyCount = report.PayPalOnlyCount,
                eshopOnlyCount = report.EshopOnlyCount
            },
            paypalTransactionCount = report.PayPalTransactionCount,
            eshopOrderCount = report.EshopOrderCount,
            matchedCount = report.MatchedCount,
            paypalOnlyCount = report.PayPalOnlyCount,
            eshopOnlyCount = report.EshopOnlyCount
        };
    }
}

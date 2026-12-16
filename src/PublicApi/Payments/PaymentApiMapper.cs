using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public static class PaymentApiMapper
{
    public static string GetShopperId(HttpContext? httpContext)
    {
        var user = httpContext?.User;
        var shopperId = user?.Identity?.Name;
        if (string.IsNullOrWhiteSpace(shopperId))
        {
            shopperId = user?.FindFirst(ClaimTypes.Name)?.Value
                ?? user?.FindFirst("name")?.Value
                ?? user?.FindFirst("preferred_username")?.Value
                ?? user?.FindFirst("sub")?.Value
                ?? user?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        }

        if (string.IsNullOrWhiteSpace(shopperId))
        {
            throw new AccessDeniedException("Authenticated shopper identity was not found in the token.");
        }

        return shopperId;
    }

    public static object ToOrder(Order order, IReadOnlyList<PaymentRefund>? refunds = null)
    {
        var refundList = refunds ?? Array.Empty<PaymentRefund>();
        var refundableAmount = order.CapturedAmount.HasValue
            ? Math.Max(0m, order.CapturedAmount.Value - order.RefundedAmount)
            : (decimal?)null;

        return new
        {
            orderId = order.Id,
            id = order.Id,
            status = order.Status.ToString(),
            orderStatus = order.Status.ToString(),
            paymentStatus = MapPaymentStatus(order.Status),
            fulfillmentStatus = MapFulfillmentStatus(order.Status),
            total = order.Total(),
            currency = order.Currency,
            orderDate = order.OrderDate,
            buyerId = order.BuyerId,
            shipToAddress = new
            {
                street = order.ShipToAddress.Street,
                city = order.ShipToAddress.City,
                state = order.ShipToAddress.State,
                country = order.ShipToAddress.Country,
                zipCode = order.ShipToAddress.ZipCode
            },
            items = order.OrderItems.Select(item => new
            {
                catalogItemId = item.ItemOrdered.CatalogItemId,
                productName = item.ItemOrdered.ProductName,
                pictureUri = item.ItemOrdered.PictureUri,
                unitPrice = item.UnitPrice,
                quantity = item.Units,
                units = item.Units
            }).ToArray(),
            payment = new
            {
                provider = "PayPal",
                currency = order.Currency,
                paypalOrderId = order.PayPalOrderId,
                authorizationId = order.PayPalAuthorizationId,
                paypalAuthorizationId = order.PayPalAuthorizationId,
                authorizationStatus = order.AuthorizationStatus,
                authorizationExpiresAt = order.AuthorizationExpiresAt,
                authorizedAt = order.AuthorizedAt,
                captureId = order.PayPalCaptureId,
                paypalCaptureId = order.PayPalCaptureId,
                captureStatus = order.CaptureStatus,
                capturedAmount = order.CapturedAmount,
                paypalFee = order.PayPalFee,
                netAmount = order.NetAmount,
                refundedAmount = order.RefundedAmount,
                refundableAmount,
                cardBrand = order.CardBrand,
                cardLast4 = order.CardLast4,
                paymentMethodId = order.PaymentMethodId,
                failureReason = order.PaymentFailureReason
            },
            paypalOrderId = order.PayPalOrderId,
            authorizationId = order.PayPalAuthorizationId,
            authorizationStatus = order.AuthorizationStatus,
            authorizationExpiresAt = order.AuthorizationExpiresAt,
            captureId = order.PayPalCaptureId,
            captureStatus = order.CaptureStatus,
            capturedAmount = order.CapturedAmount,
            paypalFee = order.PayPalFee,
            netAmount = order.NetAmount,
            refundedAmount = order.RefundedAmount,
            refundableAmount,
            cardBrand = order.CardBrand,
            cardLast4 = order.CardLast4,
            fulfilledAt = order.FulfilledAt,
            cancelledAt = order.CancelledAt,
            refunds = refundList.Select(ToRefund).ToArray()
        };
    }

    public static object ToPaymentMethod(PaymentMethod paymentMethod)
    {
        return new
        {
            paymentMethodId = paymentMethod.Id,
            id = paymentMethod.Id,
            brand = paymentMethod.Brand,
            last4 = paymentMethod.Last4,
            expiryMonth = paymentMethod.ExpiryMonth,
            expiryYear = paymentMethod.ExpiryYear,
            alias = paymentMethod.Alias,
            createdAt = paymentMethod.CreatedAt
        };
    }

    public static object ToRefund(PaymentRefund refund)
    {
        return new
        {
            refundId = refund.Id,
            id = refund.Id,
            orderId = refund.OrderId,
            paypalRefundId = refund.PayPalRefundId,
            amount = refund.Amount,
            currency = refund.Currency,
            status = refund.Status,
            idempotencyKey = refund.IdempotencyKey,
            paypalFee = refund.PayPalFee,
            netAmount = refund.NetAmount,
            note = refund.Note,
            createdAt = refund.CreatedAt
        };
    }

    public static object ToReconciliation(ReconciliationReport report)
    {
        return new
        {
            from = report.From,
            to = report.To,
            transactions = report.Transactions.Select(t => new
            {
                transactionId = t.TransactionId,
                paypalReferenceId = t.PayPalReferenceId,
                paypalReferenceIdType = t.PayPalReferenceIdType,
                eventCode = t.EventCode,
                transactionEventCode = t.EventCode,
                status = t.Status,
                transactionStatus = t.Status,
                amount = t.Amount,
                fee = t.Fee,
                currency = t.Currency,
                initiationDate = t.InitiationDate,
                customId = t.CustomId,
                customField = t.CustomId,
                invoiceId = t.InvoiceId,
                subject = t.Subject,
                note = t.Note
            }).ToArray(),
            matched = report.Matched.Select(m => new
            {
                orderId = m.OrderId,
                orderStatus = m.OrderStatus,
                transactionId = m.TransactionId,
                eventCode = m.EventCode,
                transactionStatus = m.TransactionStatus,
                amount = m.Amount,
                currency = m.Currency
            }).ToArray(),
            unmatchedPayPalTransactions = report.UnmatchedPayPalTransactions.Select(t => new
            {
                transactionId = t.TransactionId,
                paypalReferenceId = t.PayPalReferenceId,
                paypalReferenceIdType = t.PayPalReferenceIdType,
                eventCode = t.EventCode,
                transactionEventCode = t.EventCode,
                status = t.Status,
                transactionStatus = t.Status,
                amount = t.Amount,
                fee = t.Fee,
                currency = t.Currency,
                initiationDate = t.InitiationDate,
                customId = t.CustomId,
                customField = t.CustomId,
                invoiceId = t.InvoiceId,
                subject = t.Subject,
                note = t.Note
            }).ToArray(),
            unmatchedOrders = report.UnmatchedOrders.Select(ToReconciliationOrder).ToArray(),
            unmatchedEshopOrders = report.UnmatchedOrders.Select(ToReconciliationOrder).ToArray(),
            orders = report.Orders.Select(ToReconciliationOrder).ToArray(),
            counts = new
            {
                transactions = report.Transactions.Count,
                matched = report.Matched.Count,
                unmatchedPayPalTransactions = report.UnmatchedPayPalTransactions.Count,
                unmatchedOrders = report.UnmatchedOrders.Count
            }
        };
    }

    private static object ToReconciliationOrder(ReconciliationOrder order)
    {
        return new
        {
            orderId = order.OrderId,
            buyerId = order.BuyerId,
            status = order.Status,
            total = order.Total,
            currency = order.Currency,
            orderDate = order.OrderDate,
            paypalOrderId = order.PayPalOrderId,
            authorizationId = order.PayPalAuthorizationId,
            captureId = order.PayPalCaptureId,
            capturedAmount = order.CapturedAmount,
            refundedAmount = order.RefundedAmount,
            matchedTransactionIds = order.MatchedTransactionIds
        };
    }

    private static string MapPaymentStatus(OrderStatus status)
    {
        return status switch
        {
            OrderStatus.AwaitingPayment => "AwaitingPayment",
            OrderStatus.Authorized => "Authorized",
            OrderStatus.Fulfilled => "Captured",
            OrderStatus.Cancelled => "Cancelled",
            OrderStatus.PartiallyRefunded => "PartiallyRefunded",
            OrderStatus.Refunded => "Refunded",
            _ => status.ToString()
        };
    }

    private static string MapFulfillmentStatus(OrderStatus status)
    {
        return status switch
        {
            OrderStatus.Fulfilled => "Fulfilled",
            OrderStatus.Cancelled => "Cancelled",
            OrderStatus.AwaitingPayment => "NotFulfilled",
            OrderStatus.Authorized => "NotFulfilled",
            OrderStatus.PartiallyRefunded => "Fulfilled",
            OrderStatus.Refunded => "Fulfilled",
            _ => status.ToString()
        };
    }
}

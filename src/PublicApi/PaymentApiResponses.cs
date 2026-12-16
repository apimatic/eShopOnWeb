using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Text.Json.Serialization;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.PublicApi;

public class OrderItemResponse
{
    public int CatalogItemId { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public decimal UnitPrice { get; set; }
    public int Quantity { get; set; }
    public decimal LineTotal => UnitPrice * Quantity;
}

public class PaymentDetailsResponse
{
    public string Status { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    [JsonPropertyName("paypalOrderId")]
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    [JsonPropertyName("paypalFee")]
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public decimal RefundedAmount { get; set; }
    public decimal? RemainingRefundable { get; set; }
    public int? PaymentMethodId { get; set; }
    public DateTimeOffset? PaidAt { get; set; }
    public DateTimeOffset? FulfilledAt { get; set; }
    public DateTimeOffset? CancelledAt { get; set; }
}

public class RefundResponse
{
    public int RefundId { get; set; }
    public int OrderId { get; set; }
    [JsonPropertyName("paypalRefundId")]
    public string? PayPalRefundId { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;
    public string? Reason { get; set; }
    [JsonPropertyName("paypalFee")]
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public decimal? TotalRefundedAmount { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public class OrderResponse
{
    public int OrderId { get; set; }
    public string Status { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public DateTimeOffset OrderDate { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public List<OrderItemResponse> Items { get; set; } = new();
    public PaymentDetailsResponse Payment { get; set; } = new();
    public List<RefundResponse> Refunds { get; set; } = new();

    [JsonPropertyName("paypalOrderId")]
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    [JsonPropertyName("paypalFee")]
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public decimal RefundedAmount { get; set; }
    public decimal? RemainingRefundable { get; set; }
    public int? PaymentMethodId { get; set; }
    public DateTimeOffset? PaidAt { get; set; }
    public DateTimeOffset? FulfilledAt { get; set; }
    public DateTimeOffset? CancelledAt { get; set; }
}

public class OrderResponseWrapper
{
    public int OrderId { get; set; }
    public string Status { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public DateTimeOffset OrderDate { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public List<OrderItemResponse> Items { get; set; } = new();
    public PaymentDetailsResponse Payment { get; set; } = new();
    public List<RefundResponse> Refunds { get; set; } = new();
    [JsonPropertyName("paypalOrderId")]
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    [JsonPropertyName("paypalFee")]
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public decimal RefundedAmount { get; set; }
    public decimal? RemainingRefundable { get; set; }
    public int? PaymentMethodId { get; set; }
    public DateTimeOffset? PaidAt { get; set; }
    public DateTimeOffset? FulfilledAt { get; set; }
    public DateTimeOffset? CancelledAt { get; set; }
}

public class RefundResponseWrapper
{
    public int RefundId { get; set; }
    [JsonPropertyName("paypalRefundId")]
    public string? PayPalRefundId { get; set; }
    public int OrderId { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;
    public string? Reason { get; set; }
    public decimal TotalRefunded { get; set; }
    public decimal RemainingRefundable { get; set; }
    public string OrderStatus { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public bool IdempotentReplay { get; set; }
    public RefundResponse Refund { get; set; } = new();
}

public class PaymentMethodResponse
{
    public int PaymentMethodId { get; set; }
    public string? Last4 { get; set; }
    public string? Brand { get; set; }
    public string? Expiry { get; set; }
    public string? CardholderName { get; set; }
    public string? Alias { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public PaymentMethodCardResponse Card { get; set; } = new();
}

public class PaymentMethodCardResponse
{
    public string? Last4 { get; set; }
    public string? Brand { get; set; }
    public string? Expiry { get; set; }
    public string? CardholderName { get; set; }
}

public class PaymentMethodListResponse
{
    public List<PaymentMethodResponse> PaymentMethods { get; set; } = new();
    public List<PaymentMethodResponse> Items => PaymentMethods;
    public int Count => PaymentMethods.Count;
}

public class MyOrdersResponse
{
    public List<OrderResponse> Orders { get; set; } = new();
    public List<OrderResponse> Items => Orders;
    public int Count => Orders.Count;
}

public static class PaymentEndpointHelpers
{
    public static string GetBuyerId(ClaimsPrincipal? user)
    {
        var identity = user?.Identity?.Name;
        if (string.IsNullOrWhiteSpace(identity))
        {
            identity = user?.FindFirst(ClaimTypes.Name)?.Value
                ?? user?.FindFirst("name")?.Value
                ?? user?.FindFirst("unique_name")?.Value
                ?? user?.FindFirst(ClaimTypes.Email)?.Value;
        }
        if (string.IsNullOrWhiteSpace(identity))
        {
            throw new PaymentOperationException("Authenticated shopper identity is missing.", 401);
        }
        return identity;
    }

    public static OrderResponse ToOrderResponse(OrderDetails details)
    {
        var order = details.Order;
        var total = order.Total();
        var remaining = order.CapturedAmount.HasValue
            ? Math.Max(0m, decimal.Round(order.CapturedAmount.Value - order.RefundedAmount, 2))
            : (decimal?)null;

        var payment = new PaymentDetailsResponse
        {
            Status = order.PaymentStatus.ToString(),
            Amount = total,
            Currency = order.Currency,
            PayPalOrderId = order.PayPalOrderId,
            AuthorizationId = order.AuthorizationId,
            AuthorizationStatus = order.AuthorizationStatus,
            AuthorizationExpiresAt = order.AuthorizationExpiresAt,
            CaptureId = order.CaptureId,
            CaptureStatus = order.CaptureStatus,
            CapturedAmount = order.CapturedAmount,
            PayPalFee = order.PayPalFee,
            NetAmount = order.NetAmount,
            RefundedAmount = order.RefundedAmount,
            RemainingRefundable = remaining,
            PaymentMethodId = order.PaymentMethodId,
            PaidAt = order.PaidAt,
            FulfilledAt = order.FulfilledAt,
            CancelledAt = order.CancelledAt
        };

        return new OrderResponse
        {
            OrderId = order.Id,
            Status = order.Status.ToString(),
            PaymentStatus = order.PaymentStatus.ToString(),
            Total = total,
            Currency = order.Currency,
            OrderDate = order.OrderDate,
            BuyerId = order.BuyerId,
            Items = order.OrderItems.Select(i => new OrderItemResponse
            {
                CatalogItemId = i.ItemOrdered.CatalogItemId,
                ProductName = i.ItemOrdered.ProductName,
                UnitPrice = i.UnitPrice,
                Quantity = i.Units
            }).ToList(),
            Payment = payment,
            Refunds = details.Refunds.Select(ToRefundResponse).ToList(),
            PayPalOrderId = order.PayPalOrderId,
            AuthorizationId = order.AuthorizationId,
            AuthorizationStatus = order.AuthorizationStatus,
            AuthorizationExpiresAt = order.AuthorizationExpiresAt,
            CaptureId = order.CaptureId,
            CaptureStatus = order.CaptureStatus,
            CapturedAmount = order.CapturedAmount,
            PayPalFee = order.PayPalFee,
            NetAmount = order.NetAmount,
            RefundedAmount = order.RefundedAmount,
            RemainingRefundable = remaining,
            PaymentMethodId = order.PaymentMethodId,
            PaidAt = order.PaidAt,
            FulfilledAt = order.FulfilledAt,
            CancelledAt = order.CancelledAt
        };
    }

    public static RefundResponse ToRefundResponse(PaymentRefund refund)
    {
        return new RefundResponse
        {
            RefundId = refund.Id,
            OrderId = refund.OrderId,
            PayPalRefundId = refund.PayPalRefundId,
            Amount = refund.Amount,
            Currency = refund.Currency,
            Status = refund.Status,
            IdempotencyKey = refund.IdempotencyKey,
            Reason = refund.Reason,
            PayPalFee = refund.PayPalFee,
            NetAmount = refund.NetAmount,
            TotalRefundedAmount = refund.TotalRefundedAmount,
            CreatedAt = refund.CreatedAt
        };
    }

    public static RefundResponseWrapper ToRefundResponseWrapper(RefundResult result)
    {
        var refund = ToRefundResponse(result.Refund);
        return new RefundResponseWrapper
        {
            RefundId = refund.RefundId,
            PayPalRefundId = refund.PayPalRefundId,
            OrderId = result.Order.Id,
            Amount = refund.Amount,
            Currency = refund.Currency,
            Status = refund.Status,
            IdempotencyKey = refund.IdempotencyKey,
            Reason = refund.Reason,
            TotalRefunded = result.TotalRefunded,
            RemainingRefundable = result.RemainingRefundable,
            OrderStatus = result.Order.Status.ToString(),
            PaymentStatus = result.Order.PaymentStatus.ToString(),
            IdempotentReplay = result.IdempotentReplay,
            Refund = refund
        };
    }

    public static PaymentMethodResponse ToPaymentMethodResponse(PaymentMethod paymentMethod)
    {
        return new PaymentMethodResponse
        {
            PaymentMethodId = paymentMethod.Id,
            Last4 = paymentMethod.Last4,
            Brand = paymentMethod.Brand,
            Expiry = paymentMethod.Expiry,
            CardholderName = paymentMethod.CardholderName,
            Alias = paymentMethod.Alias,
            CreatedAt = paymentMethod.CreatedAt,
            Card = new PaymentMethodCardResponse
            {
                Last4 = paymentMethod.Last4,
                Brand = paymentMethod.Brand,
                Expiry = paymentMethod.Expiry,
                CardholderName = paymentMethod.CardholderName
            }
        };
    }
}

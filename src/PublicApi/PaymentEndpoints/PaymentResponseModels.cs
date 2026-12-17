using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Models;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class OrderItemDto
{
    public int CatalogItemId { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public string PictureUri { get; set; } = string.Empty;
    public decimal UnitPrice { get; set; }
    public int Quantity { get; set; }
}

public class OrderRefundDto
{
    [JsonPropertyName("refundId")]
    public string RefundId { get; set; } = string.Empty;

    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}

public class OrderPaymentDto
{
    public string Status { get; set; } = string.Empty;

    [JsonPropertyName("paypalOrderId")]
    public string? PaypalOrderId { get; set; }

    public string? InvoiceId { get; set; }
    public string? PaymentMethodType { get; set; }
    public int? PaymentMethodId { get; set; }
    public string? CardLast4 { get; set; }
    public string? CardBrand { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public decimal? AuthorizedAmount { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }

    [JsonPropertyName("paypalFee")]
    public decimal? PaypalFee { get; set; }

    public decimal? NetAmount { get; set; }
    public decimal RefundedAmount { get; set; }
    public decimal RefundableAmount { get; set; }
    public string? Currency { get; set; }
    public List<OrderRefundDto> Refunds { get; set; } = new();
}

public class OrderResponse
{
    [JsonPropertyName("orderId")]
    public int OrderId { get; set; }

    public string BuyerId { get; set; } = string.Empty;
    public DateTimeOffset OrderDate { get; set; }
    public decimal Total { get; set; }
    public string? Currency { get; set; }
    public string PaymentStatus { get; set; } = string.Empty;
    public string FulfilmentStatus { get; set; } = string.Empty;

    [JsonPropertyName("paypalOrderId")]
    public string? PaypalOrderId { get; set; }

    public string? InvoiceId { get; set; }
    public string? PaymentMethodType { get; set; }
    public int? PaymentMethodId { get; set; }
    public string? CardLast4 { get; set; }
    public string? CardBrand { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public decimal? AuthorizedAmount { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }

    [JsonPropertyName("paypalFee")]
    public decimal? PaypalFee { get; set; }

    public decimal? NetAmount { get; set; }
    public decimal RefundedAmount { get; set; }
    public decimal RefundableAmount { get; set; }
    public DateTimeOffset? PaidAt { get; set; }
    public DateTimeOffset? FulfilledAt { get; set; }
    public DateTimeOffset? CancelledAt { get; set; }
    public DateTimeOffset? RefundedAt { get; set; }
    public List<OrderRefundDto> Refunds { get; set; } = new();
    public List<OrderItemDto> Items { get; set; } = new();
    public OrderPaymentDto Payment { get; set; } = new();
}

public class RefundResponse
{
    [JsonPropertyName("refundId")]
    public string RefundId { get; set; } = string.Empty;

    public int OrderId { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;
    public bool AlreadyExisted { get; set; }
    public decimal TotalRefunded { get; set; }
    public decimal RemainingRefundable { get; set; }
    public decimal CapturedAmount { get; set; }
    public string PaymentStatus { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public OrderResponse Order { get; set; } = new();
}

public class PaymentMethodResponse
{
    [JsonPropertyName("paymentMethodId")]
    public int PaymentMethodId { get; set; }

    public string? Alias { get; set; }
    public string? Last4 { get; set; }
    public string? Brand { get; set; }
    public string? Expiry { get; set; }
    public string? CardholderName { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public class DeletePaymentMethodResponse
{
    public int PaymentMethodId { get; set; }
    public bool Deleted { get; set; }
}

public static class PaymentResponseMapper
{
    public static OrderResponse ToResponse(Order order)
    {
        var refunds = order.Refunds
            .OrderBy(r => r.CreatedAt)
            .Select(r => new OrderRefundDto
            {
                RefundId = r.RefundId,
                Amount = r.Amount,
                Currency = r.Currency,
                Status = r.Status,
                IdempotencyKey = r.IdempotencyKey,
                CreatedAt = r.CreatedAt
            })
            .ToList();

        var payment = new OrderPaymentDto
        {
            Status = order.PaymentStatus.ToString(),
            PaypalOrderId = order.PayPalOrderId,
            InvoiceId = order.InvoiceId,
            PaymentMethodType = order.PaymentMethodType,
            PaymentMethodId = order.PaymentMethodId,
            CardLast4 = order.CardLast4,
            CardBrand = order.CardBrand,
            AuthorizationId = order.AuthorizationId,
            AuthorizationStatus = order.AuthorizationStatus,
            AuthorizationExpiresAt = order.AuthorizationExpiresAt,
            AuthorizedAmount = order.AuthorizedAmount,
            CaptureId = order.CaptureId,
            CaptureStatus = order.CaptureStatus,
            CapturedAmount = order.CapturedAmount,
            PaypalFee = order.PayPalFee,
            NetAmount = order.NetAmount,
            RefundedAmount = order.RefundedAmount,
            RefundableAmount = order.RefundableAmount,
            Currency = order.Currency,
            Refunds = refunds
        };

        return new OrderResponse
        {
            OrderId = order.Id,
            BuyerId = order.BuyerId,
            OrderDate = order.OrderDate,
            Total = order.Total(),
            Currency = order.Currency,
            PaymentStatus = order.PaymentStatus.ToString(),
            FulfilmentStatus = order.FulfilmentStatus.ToString(),
            PaypalOrderId = order.PayPalOrderId,
            InvoiceId = order.InvoiceId,
            PaymentMethodType = order.PaymentMethodType,
            PaymentMethodId = order.PaymentMethodId,
            CardLast4 = order.CardLast4,
            CardBrand = order.CardBrand,
            AuthorizationId = order.AuthorizationId,
            AuthorizationStatus = order.AuthorizationStatus,
            AuthorizationExpiresAt = order.AuthorizationExpiresAt,
            AuthorizedAmount = order.AuthorizedAmount,
            CaptureId = order.CaptureId,
            CaptureStatus = order.CaptureStatus,
            CapturedAmount = order.CapturedAmount,
            PaypalFee = order.PayPalFee,
            NetAmount = order.NetAmount,
            RefundedAmount = order.RefundedAmount,
            RefundableAmount = order.RefundableAmount,
            PaidAt = order.PaidAt,
            FulfilledAt = order.FulfilledAt,
            CancelledAt = order.CancelledAt,
            RefundedAt = order.RefundedAt,
            Refunds = refunds,
            Items = order.OrderItems.Select(item => new OrderItemDto
            {
                CatalogItemId = item.ItemOrdered.CatalogItemId,
                ProductName = item.ItemOrdered.ProductName,
                PictureUri = item.ItemOrdered.PictureUri,
                UnitPrice = item.UnitPrice,
                Quantity = item.Units
            }).ToList(),
            Payment = payment
        };
    }

    public static RefundResponse ToResponse(RefundResult result)
    {
        return new RefundResponse
        {
            RefundId = result.Refund.RefundId,
            OrderId = result.Order.Id,
            Amount = result.Refund.Amount,
            Currency = result.Refund.Currency,
            Status = result.Refund.Status,
            IdempotencyKey = result.Refund.IdempotencyKey,
            AlreadyExisted = result.AlreadyExisted,
            TotalRefunded = result.Order.RefundedAmount,
            RemainingRefundable = result.Order.RefundableAmount,
            CapturedAmount = result.Order.CapturedAmount ?? 0m,
            PaymentStatus = result.Order.PaymentStatus.ToString(),
            CreatedAt = result.Refund.CreatedAt,
            Order = ToResponse(result.Order)
        };
    }

    public static PaymentMethodResponse ToResponse(PaymentMethod paymentMethod)
    {
        return new PaymentMethodResponse
        {
            PaymentMethodId = paymentMethod.Id,
            Alias = paymentMethod.Alias,
            Last4 = paymentMethod.Last4,
            Brand = paymentMethod.Brand,
            Expiry = paymentMethod.Expiry,
            CardholderName = paymentMethod.CardholderName,
            CreatedAt = paymentMethod.CreatedAt
        };
    }
}

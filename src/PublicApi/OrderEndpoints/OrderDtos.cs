using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class OrderDto : BaseResponse
{
    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    public decimal Total { get; set; }
    public decimal? AuthorizedAmount { get; set; }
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
    public int? PaymentMethodId { get; set; }
    public DateTimeOffset OrderDate { get; set; }
    public DateTimeOffset? FulfilledAt { get; set; }
    public DateTimeOffset? CancelledAt { get; set; }
    public List<OrderItemDto> Items { get; set; } = new();
    public List<RefundDto> Refunds { get; set; } = new();
}

public class OrderItemDto
{
    public int CatalogItemId { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public decimal UnitPrice { get; set; }
    public int Quantity { get; set; }
    public decimal LineTotal { get; set; }
}

public class RefundDto
{
    public string RefundId { get; set; } = string.Empty;
    public int PaymentRefundId { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;
    public string? Reason { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public class MyOrdersResponse : BaseResponse
{
    public List<OrderDto> Orders { get; set; } = new();
}

public class RefundResponse : BaseResponse
{
    public string RefundId { get; set; } = string.Empty;
    public int PaymentRefundId { get; set; }
    public int OrderId { get; set; }
    public string Status { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public decimal TotalRefunded { get; set; }
    public string OrderStatus { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public string? IdempotencyKey { get; set; }
    public string? Reason { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public class PaymentMethodDto : BaseResponse
{
    public int PaymentMethodId { get; set; }
    public string Brand { get; set; } = string.Empty;
    public string Last4 { get; set; } = string.Empty;
    public string Expiry { get; set; } = string.Empty;
    public string CardholderName { get; set; } = string.Empty;
    public string MaskedNumber { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}

public class ListPaymentMethodsResponse : BaseResponse
{
    public List<PaymentMethodDto> PaymentMethods { get; set; } = new();
}

public class DeletePaymentMethodResponse : BaseResponse
{
    public int PaymentMethodId { get; set; }
    public bool Deleted { get; set; }
}

public static class PaymentEndpointMapping
{
    public static OrderDto ToDto(Order order, string configuredCurrency)
    {
        var payment = order.Payment;
        var currency = !string.IsNullOrWhiteSpace(payment?.Currency)
            ? payment!.Currency
            : configuredCurrency;

        var dto = new OrderDto
        {
            OrderId = order.Id,
            BuyerId = order.BuyerId,
            Status = order.Status,
            PaymentStatus = payment?.Status ?? PaymentStatuses.Unpaid,
            Currency = currency,
            Total = CardNormalizer.RoundMoney(order.Total()),
            AuthorizedAmount = payment?.Amount,
            PayPalOrderId = payment?.PayPalOrderId,
            AuthorizationId = payment?.AuthorizationId,
            AuthorizationStatus = payment?.AuthorizationStatus,
            AuthorizationExpiresAt = payment?.AuthorizationExpiresAt,
            CaptureId = payment?.CaptureId,
            CaptureStatus = payment?.CaptureStatus,
            CapturedAmount = payment?.CapturedAmount,
            PayPalFee = payment?.PayPalFee,
            NetAmount = payment?.NetAmount,
            RefundedAmount = payment != null ? CardNormalizer.RoundMoney(payment.RefundedAmount()) : 0m,
            PaymentMethodId = payment?.PaymentMethodId,
            OrderDate = order.OrderDate,
            FulfilledAt = order.FulfilledAt,
            CancelledAt = order.CancelledAt,
            Items = order.OrderItems.Select(i => new OrderItemDto
            {
                CatalogItemId = i.ItemOrdered.CatalogItemId,
                ProductName = i.ItemOrdered.ProductName,
                UnitPrice = i.UnitPrice,
                Quantity = i.Units,
                LineTotal = CardNormalizer.RoundMoney(i.UnitPrice * i.Units)
            }).ToList(),
            Refunds = payment?.Refunds.Select(r => new RefundDto
            {
                RefundId = r.PayPalRefundId,
                PaymentRefundId = r.Id,
                Amount = r.Amount,
                Currency = r.Currency,
                Status = r.Status,
                IdempotencyKey = r.IdempotencyKey,
                Reason = r.NoteToPayer,
                CreatedAt = r.CreatedAt
            }).ToList() ?? new List<RefundDto>()
        };

        return dto;
    }

    public static PaymentMethodDto ToDto(PaymentMethod paymentMethod)
    {
        var last4 = paymentMethod.Last4 ?? string.Empty;
        return new PaymentMethodDto
        {
            PaymentMethodId = paymentMethod.Id,
            Brand = paymentMethod.Brand ?? string.Empty,
            Last4 = last4,
            Expiry = paymentMethod.Expiry ?? string.Empty,
            CardholderName = paymentMethod.CardholderName ?? string.Empty,
            MaskedNumber = "**** **** **** " + last4,
            CreatedAt = paymentMethod.CreatedAt
        };
    }

    public static string? GetCallerIdentity(HttpContext httpContext)
    {
        var user = httpContext.User;
        if (user == null)
        {
            return null;
        }

        return user.FindFirst(ClaimTypes.Name)?.Value
               ?? user.FindFirst("unique_name")?.Value
               ?? user.FindFirst("name")?.Value
               ?? user.Identity?.Name;
    }

    public static string FormatDate(DateTimeOffset value)
    {
        return value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    }
}

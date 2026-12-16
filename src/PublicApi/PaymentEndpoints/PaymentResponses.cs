using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.Infrastructure.Payments;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class PaymentDto
{
    public string Status { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;

    [JsonPropertyName("paypalOrderId")]
    public string? PayPalOrderId { get; set; }

    public string? InvoiceId { get; set; }
    public string? CustomId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public decimal? AuthorizedAmount { get; set; }
    public DateTimeOffset? AuthorizedAt { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }

    [JsonPropertyName("paypalFee")]
    public decimal? PayPalFee { get; set; }

    public decimal? NetAmount { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }
    public DateTimeOffset? VoidedAt { get; set; }
    public decimal TotalRefunded { get; set; }
    public decimal RemainingRefundable { get; set; }
    public List<RefundDto> Refunds { get; set; } = new();
}

public class RefundDto
{
    public string RefundId { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;

    [JsonPropertyName("paypalFee")]
    public decimal? PayPalFee { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

public class OrderItemDto
{
    public int CatalogItemId { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public decimal UnitPrice { get; set; }
    public int Units { get; set; }
    public string PictureUri { get; set; } = string.Empty;
}

public class OrderAddressDto
{
    public string Street { get; set; } = string.Empty;
    public string City { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public string Country { get; set; } = string.Empty;
    public string ZipCode { get; set; } = string.Empty;
}

public class OrderDto
{
    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public DateTimeOffset OrderDate { get; set; }
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public OrderAddressDto ShipToAddress { get; set; } = new();
    public List<OrderItemDto> Items { get; set; } = new();
    public PaymentDto? Payment { get; set; }
}

public class PaymentMethodDto
{
    public int PaymentMethodId { get; set; }
    public string Brand { get; set; } = string.Empty;
    public string Last4 { get; set; } = string.Empty;
    public string Expiry { get; set; } = string.Empty;
    public string? CardType { get; set; }
    public string Alias { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}

public static class PaymentDtoMapper
{
    public static PaymentDto? ToDto(OrderPayment? payment)
    {
        if (payment is null)
        {
            return null;
        }

        var refunds = payment.Refunds
            .OrderBy(r => r.CreatedAt)
            .Select(r => new RefundDto
            {
                RefundId = r.PayPalRefundId,
                IdempotencyKey = r.IdempotencyKey,
                Amount = r.Amount,
                Currency = r.Currency,
                Status = r.Status,
                PayPalFee = r.PayPalFee,
                CreatedAt = r.CreatedAt
            })
            .ToList();

        var totalRefunded = Math.Round(refunds
            .Where(r => !string.Equals(r.Status, "FAILED", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(r.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase))
            .Sum(r => r.Amount), 2, MidpointRounding.AwayFromZero);
        var captured = payment.CapturedAmount ?? 0m;
        var remaining = Math.Round(Math.Max(0m, captured - totalRefunded), 2, MidpointRounding.AwayFromZero);

        return new PaymentDto
        {
            Status = payment.Status.ToString(),
            Currency = payment.Currency,
            PayPalOrderId = payment.PayPalOrderId,
            InvoiceId = payment.InvoiceId,
            CustomId = payment.CustomId,
            AuthorizationId = payment.AuthorizationId,
            AuthorizationStatus = payment.AuthorizationStatus,
            AuthorizationExpiresAt = payment.AuthorizationExpiresAt,
            AuthorizedAmount = payment.AuthorizedAmount,
            AuthorizedAt = payment.AuthorizedAt,
            CaptureId = payment.CaptureId,
            CaptureStatus = payment.CaptureStatus,
            CapturedAmount = payment.CapturedAmount,
            PayPalFee = payment.PayPalFee,
            NetAmount = payment.NetAmount,
            CapturedAt = payment.CapturedAt,
            VoidedAt = payment.VoidedAt,
            TotalRefunded = totalRefunded,
            RemainingRefundable = remaining,
            Refunds = refunds
        };
    }

    public static OrderDto ToOrderDto(Order order)
    {
        var payment = ToDto(order.Payment);
        return new OrderDto
        {
            OrderId = order.Id,
            BuyerId = order.BuyerId,
            Status = order.Status.ToString(),
            OrderDate = order.OrderDate,
            Total = Math.Round(order.Total(), 2, MidpointRounding.AwayFromZero),
            Currency = payment?.Currency ?? string.Empty,
            ShipToAddress = new OrderAddressDto
            {
                Street = order.ShipToAddress.Street,
                City = order.ShipToAddress.City,
                State = order.ShipToAddress.State,
                Country = order.ShipToAddress.Country,
                ZipCode = order.ShipToAddress.ZipCode
            },
            Items = order.OrderItems.Select(i => new OrderItemDto
            {
                CatalogItemId = i.ItemOrdered.CatalogItemId,
                ProductName = i.ItemOrdered.ProductName,
                UnitPrice = i.UnitPrice,
                Units = i.Units,
                PictureUri = i.ItemOrdered.PictureUri
            }).ToList(),
            Payment = payment
        };
    }

    public static PaymentMethodDto ToDto(PaymentMethod method)
    {
        var brand = method.Brand ?? "UNKNOWN";
        var last4 = method.Last4 ?? string.Empty;
        var expiry = method.Expiry ?? string.Empty;
        return new PaymentMethodDto
        {
            PaymentMethodId = method.Id,
            Brand = brand,
            Last4 = last4,
            Expiry = expiry,
            CardType = method.CardType,
            Alias = method.Alias ?? $"{brand} ending in {last4}",
            Description = $"{brand} ending in {last4}" + (string.IsNullOrWhiteSpace(expiry) ? string.Empty : $" (expires {expiry})"),
            CreatedAt = method.CreatedAt
        };
    }
}

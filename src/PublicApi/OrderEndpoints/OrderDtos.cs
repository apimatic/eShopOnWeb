using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public sealed class CreateOrderItemRequest
{
    public int CatalogItemId { get; set; }
    public int Id { get; set; }
    public int ProductId { get; set; }
    public int Quantity { get; set; }
    public int Qty { get; set; }
}

public sealed class ShippingAddressRequest
{
    public string? Street { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? ZipCode { get; set; }
    public string? Zip { get; set; }
}

public sealed class CreateOrderRequest : BaseRequest
{
    public List<CreateOrderItemRequest> Items { get; set; } = new();
    public ShippingAddressRequest? ShippingAddress { get; set; }
    public ShippingAddressRequest? Address { get; set; }
    public int? CatalogItemId { get; set; }
    public int? Quantity { get; set; }
}

public sealed class PayOrderRequest : CardDetailsRequest
{
    public int OrderId { get; set; }
    public JsonElement? PaymentMethodId { get; set; }
    public JsonElement? SavedPaymentMethodId { get; set; }
    public JsonElement? SavedCardId { get; set; }
}

public sealed class FulfilOrderRequest : BaseRequest
{
    public int OrderId { get; set; }

    public FulfilOrderRequest() { }

    public FulfilOrderRequest(int orderId)
    {
        OrderId = orderId;
    }
}

public sealed class CancelOrderRequest : BaseRequest
{
    public int OrderId { get; set; }

    public CancelOrderRequest() { }

    public CancelOrderRequest(int orderId)
    {
        OrderId = orderId;
    }
}

public sealed class RefundOrderRequest : BaseRequest
{
    public int OrderId { get; set; }
    public JsonElement? Amount { get; set; }
    public string? IdempotencyKey { get; set; }
    public string? NoteToPayer { get; set; }
    public string? Reason { get; set; }
}

public sealed class ReconciliationRequest : BaseRequest
{
    public string? From { get; set; }
    public string? To { get; set; }
}

public sealed class ShippingAddressDto
{
    public string Street { get; set; } = string.Empty;
    public string City { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public string Country { get; set; } = string.Empty;
    public string ZipCode { get; set; } = string.Empty;
}

public sealed class OrderItemDto
{
    public int CatalogItemId { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public string PictureUri { get; set; } = string.Empty;
    public decimal UnitPrice { get; set; }
    public int Quantity { get; set; }
    public decimal LineTotal { get; set; }
}

public sealed class RefundDto
{
    public string RefundId { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;
    public string? Note { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class CardSummaryDto
{
    public string? Brand { get; set; }
    public string? Last4 { get; set; }
}

public sealed class OrderPaymentDto
{
    public string Status { get; set; } = string.Empty;
    [JsonPropertyName("paypalOrderId")]
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public decimal? AuthorizedAmount { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    [JsonPropertyName("paypalFee")]
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }
    public decimal RefundedAmount { get; set; }
    public decimal RemainingRefundableAmount { get; set; }
    public CardSummaryDto? Card { get; set; }
    public List<RefundDto> Refunds { get; set; } = new();
}

public sealed class OrderResponse : BaseResponse
{
    public int OrderId { get; set; }
    public string Status { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public DateTimeOffset OrderDate { get; set; }
    public ShippingAddressDto ShipToAddress { get; set; } = new();
    public List<OrderItemDto> Items { get; set; } = new();
    public OrderPaymentDto Payment { get; set; } = new();

    [JsonPropertyName("paypalOrderId")]
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public decimal? AuthorizedAmount { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    [JsonPropertyName("paypalFee")]
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }
    public decimal RefundedAmount { get; set; }
    public decimal RemainingRefundableAmount { get; set; }
    public List<RefundDto> Refunds { get; set; } = new();
}

public sealed class GetMyOrdersResponse : BaseResponse
{
    public List<OrderResponse> Orders { get; set; } = new();
}

public sealed class RefundResponse : BaseResponse
{
    public int OrderId { get; set; }
    public string RefundId { get; set; } = string.Empty;
    [JsonPropertyName("paypalRefundId")]
    public string PayPalRefundId { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string RefundStatus { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;
    public string? Note { get; set; }
    public string OrderStatus { get; set; } = string.Empty;
    public decimal TotalRefundedAmount { get; set; }
    public decimal RemainingRefundableAmount { get; set; }
    public OrderResponse Order { get; set; } = new();
}

public static class OrderResponseMapper
{
    public static OrderResponse Map(OrderWithRefunds data)
    {
        var order = data.Order;
        var currency = order.PaymentCurrency ?? string.Empty;
        var refundDtos = data.Refunds.Select(r => new RefundDto
        {
            RefundId = r.PayPalRefundId,
            Amount = r.Amount,
            Currency = r.Currency,
            Status = r.Status,
            IdempotencyKey = r.IdempotencyKey,
            Note = r.Note,
            CreatedAt = r.CreatedAt
        }).ToList();

        var payment = new OrderPaymentDto
        {
            Status = order.Status.ToString(),
            PayPalOrderId = order.PayPalOrderId,
            AuthorizationId = order.PayPalAuthorizationId,
            AuthorizationStatus = order.AuthorizationStatus,
            AuthorizedAmount = order.AuthorizedAmount,
            AuthorizationExpiresAt = order.AuthorizationExpiresAt,
            CaptureId = order.PayPalCaptureId,
            CaptureStatus = order.CaptureStatus,
            CapturedAmount = order.CapturedAmount,
            PayPalFee = order.PayPalFee,
            NetAmount = order.NetAmount,
            CapturedAt = order.CapturedAt,
            RefundedAmount = order.RefundedAmount,
            RemainingRefundableAmount = order.RemainingRefundableAmount(),
            Card = order.PaymentCardBrand is null && order.PaymentCardLast4 is null
                ? null
                : new CardSummaryDto
                {
                    Brand = order.PaymentCardBrand,
                    Last4 = order.PaymentCardLast4
                },
            Refunds = refundDtos
        };

        return new OrderResponse
        {
            OrderId = order.Id,
            Status = order.Status.ToString(),
            PaymentStatus = order.Status.ToString(),
            Total = order.Total(),
            Currency = currency,
            OrderDate = order.OrderDate,
            ShipToAddress = new ShippingAddressDto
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
                PictureUri = i.ItemOrdered.PictureUri,
                UnitPrice = i.UnitPrice,
                Quantity = i.Units,
                LineTotal = i.UnitPrice * i.Units
            }).ToList(),
            Payment = payment,
            PayPalOrderId = order.PayPalOrderId,
            AuthorizationId = order.PayPalAuthorizationId,
            AuthorizationStatus = order.AuthorizationStatus,
            AuthorizationExpiresAt = order.AuthorizationExpiresAt,
            AuthorizedAmount = order.AuthorizedAmount,
            CaptureId = order.PayPalCaptureId,
            CaptureStatus = order.CaptureStatus,
            CapturedAmount = order.CapturedAmount,
            PayPalFee = order.PayPalFee,
            NetAmount = order.NetAmount,
            CapturedAt = order.CapturedAt,
            RefundedAmount = order.RefundedAmount,
            RemainingRefundableAmount = order.RemainingRefundableAmount(),
            Refunds = refundDtos
        };
    }
}

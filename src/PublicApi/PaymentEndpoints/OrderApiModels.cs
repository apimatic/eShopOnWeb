using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.PublicApi.Services;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class OrderResponse
{
    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public DateTimeOffset OrderDate { get; set; }
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public OrderAddressResponse ShipToAddress { get; set; } = new();
    public List<OrderItemResponse> Items { get; set; } = new();
    public string? PaymentInvoiceId { get; set; }
    public string? PaymentCustomId { get; set; }
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public decimal RefundedAmount { get; set; }
    public DateTimeOffset? FulfilledAt { get; set; }
    public DateTimeOffset? CancelledAt { get; set; }
    public int? PaymentMethodId { get; set; }
    public string? PaymentMethodType { get; set; }
    public List<RefundResponse> Refunds { get; set; } = new();
}

public class OrderAddressResponse
{
    public string Street { get; set; } = string.Empty;
    public string City { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public string Country { get; set; } = string.Empty;
    public string ZipCode { get; set; } = string.Empty;
}

public class OrderItemResponse
{
    public int CatalogItemId { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public string PictureUri { get; set; } = string.Empty;
    public decimal UnitPrice { get; set; }
    public int Quantity { get; set; }
    public decimal LineTotal { get; set; }
}

public class RefundResponse
{
    public int RefundId { get; set; }
    public string PayPalRefundId { get; set; } = string.Empty;
    public int OrderId { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public string? Note { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public static class OrderResponseMapper
{
    public static OrderResponse Map(OrderView view, string fallbackCurrency)
    {
        var order = view.Order;
        return new OrderResponse
        {
            OrderId = order.Id,
            BuyerId = order.BuyerId,
            Status = order.Status,
            PaymentStatus = order.PaymentStatus,
            OrderDate = order.OrderDate,
            Total = order.Total(),
            Currency = order.CaptureCurrency ?? fallbackCurrency,
            ShipToAddress = new OrderAddressResponse
            {
                Street = order.ShipToAddress.Street,
                City = order.ShipToAddress.City,
                State = order.ShipToAddress.State,
                Country = order.ShipToAddress.Country,
                ZipCode = order.ShipToAddress.ZipCode
            },
            Items = order.OrderItems.Select(item => new OrderItemResponse
            {
                CatalogItemId = item.ItemOrdered.CatalogItemId,
                ProductName = item.ItemOrdered.ProductName,
                PictureUri = item.ItemOrdered.PictureUri,
                UnitPrice = item.UnitPrice,
                Quantity = item.Units,
                LineTotal = item.UnitPrice * item.Units
            }).ToList(),
            PaymentInvoiceId = order.PaymentInvoiceId,
            PaymentCustomId = order.PaymentCustomId,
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
            FulfilledAt = order.FulfilledAt,
            CancelledAt = order.CancelledAt,
            PaymentMethodId = order.PaymentMethodId,
            PaymentMethodType = order.PaymentMethodType,
            Refunds = view.Refunds.Select(MapRefund).ToList()
        };
    }

    public static RefundResponse MapRefund(RefundRecord record)
    {
        return new RefundResponse
        {
            RefundId = record.Id,
            PayPalRefundId = record.PayPalRefundId,
            OrderId = record.OrderId,
            Amount = record.Amount,
            Currency = record.Currency,
            Status = record.Status,
            PayPalFee = record.PayPalFee,
            NetAmount = record.NetAmount,
            Note = record.Note,
            CreatedAt = record.CreatedAt
        };
    }
}



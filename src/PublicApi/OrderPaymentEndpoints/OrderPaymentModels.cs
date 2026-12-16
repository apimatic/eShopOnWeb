using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.PublicApi.OrderPaymentEndpoints;

public class AddressDto
{
    public string Street { get; set; } = string.Empty;
    public string City { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public string Country { get; set; } = string.Empty;
    public string ZipCode { get; set; } = string.Empty;
}

public class OrderItemDto
{
    public int CatalogItemId { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public string PictureUri { get; set; } = string.Empty;
    public decimal UnitPrice { get; set; }
    public int Units { get; set; }
    public decimal LineTotal { get; set; }
}

public class PaymentRefundDto
{
    public int RefundId { get; set; }
    public string IdempotencyKey { get; set; } = string.Empty;
    public string PayPalRefundId { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string? Note { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public class PaymentDto
{
    public int PaymentId { get; set; }
    public string Status { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public DateTimeOffset? AuthorizedAt { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }
    public DateTimeOffset? CancelledAt { get; set; }
    public decimal RefundedAmount { get; set; }
    public int? SavedPaymentMethodId { get; set; }
    public List<PaymentRefundDto> Refunds { get; set; } = new();
}

public class OrderDetailDto
{
    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public DateTimeOffset OrderDate { get; set; }
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public string FulfilmentStatus { get; set; } = string.Empty;
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public decimal RefundedAmount { get; set; }
    public AddressDto ShipToAddress { get; set; } = new();
    public List<OrderItemDto> Items { get; set; } = new();
    public PaymentDto? Payment { get; set; }
}

public static class OrderPaymentMapper
{
    public static OrderDetailDto ToOrderDetail(OrderWithPayment source)
    {
        var order = source.Order;
        var payment = source.Payment;
        return new OrderDetailDto
        {
            OrderId = order.Id,
            BuyerId = order.BuyerId,
            OrderDate = order.OrderDate,
            Total = Math.Round(order.Total(), 2, MidpointRounding.AwayFromZero),
            Currency = payment?.Currency ?? string.Empty,
            PaymentStatus = (payment?.Status ?? order.PaymentStatus).ToString(),
            FulfilmentStatus = order.FulfilmentStatus.ToString(),
            PayPalOrderId = payment?.PayPalOrderId,
            AuthorizationId = payment?.AuthorizationId,
            AuthorizationStatus = payment?.AuthorizationStatus,
            CaptureId = payment?.CaptureId,
            CaptureStatus = payment?.CaptureStatus,
            CapturedAmount = payment?.CapturedAmount,
            PayPalFee = payment?.PayPalFee,
            NetAmount = payment?.NetAmount,
            RefundedAmount = payment?.RefundedAmount ?? 0m,
            ShipToAddress = new AddressDto
            {
                Street = order.ShipToAddress.Street,
                City = order.ShipToAddress.City,
                State = order.ShipToAddress.State,
                Country = order.ShipToAddress.Country,
                ZipCode = order.ShipToAddress.ZipCode
            },
            Items = order.OrderItems.Select(item => new OrderItemDto
            {
                CatalogItemId = item.ItemOrdered.CatalogItemId,
                ProductName = item.ItemOrdered.ProductName,
                PictureUri = item.ItemOrdered.PictureUri,
                UnitPrice = item.UnitPrice,
                Units = item.Units,
                LineTotal = Math.Round(item.UnitPrice * item.Units, 2, MidpointRounding.AwayFromZero)
            }).ToList(),
            Payment = payment == null ? null : ToPayment(payment)
        };
    }

    public static PaymentDto ToPayment(Payment payment)
    {
        return new PaymentDto
        {
            PaymentId = payment.Id,
            Status = payment.Status.ToString(),
            Amount = payment.Amount,
            Currency = payment.Currency,
            PayPalOrderId = payment.PayPalOrderId,
            AuthorizationId = payment.AuthorizationId,
            AuthorizationStatus = payment.AuthorizationStatus,
            AuthorizationExpiresAt = payment.AuthorizationExpiresAt,
            AuthorizedAt = payment.AuthorizedAt,
            CaptureId = payment.CaptureId,
            CaptureStatus = payment.CaptureStatus,
            CapturedAmount = payment.CapturedAmount,
            PayPalFee = payment.PayPalFee,
            NetAmount = payment.NetAmount,
            CapturedAt = payment.CapturedAt,
            CancelledAt = payment.CancelledAt,
            RefundedAmount = payment.RefundedAmount,
            SavedPaymentMethodId = payment.SavedPaymentMethodId,
            Refunds = payment.Refunds.Select(r => new PaymentRefundDto
            {
                RefundId = r.Id,
                IdempotencyKey = r.IdempotencyKey,
                PayPalRefundId = r.PayPalRefundId,
                Amount = r.Amount,
                Currency = r.Currency,
                Status = r.Status,
                Note = r.Note,
                CreatedAt = r.CreatedAt
            }).ToList()
        };
    }
}

public static class EndpointIdentity
{
    public static string GetCallerId(Microsoft.AspNetCore.Http.HttpContext context)
    {
        var user = context.User;
        var name = user?.Identity?.Name;
        if (!string.IsNullOrWhiteSpace(name))
        {
            return name;
        }

        var claim = user?.Claims.FirstOrDefault(c =>
            c.Type == System.Security.Claims.ClaimTypes.Name ||
            c.Type == System.Security.Claims.ClaimTypes.NameIdentifier ||
            c.Type == "name" || c.Type == "unique_name" || c.Type == "sub");
        return claim?.Value ?? string.Empty;
    }
}

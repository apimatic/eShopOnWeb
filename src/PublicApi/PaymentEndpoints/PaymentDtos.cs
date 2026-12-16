using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class OrderActionResponse : BaseResponse
{
    public OrderActionResponse() { }
    public OrderActionResponse(Guid correlationId) : base(correlationId) { }

    public int OrderId { get; set; }
    public int Id { get; set; }
    public string Status { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public string FulfilmentStatus { get; set; } = string.Empty;
    [JsonPropertyName("paypalOrderId")]
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public decimal? AuthorizedAmount { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    [JsonPropertyName("paypalFee")]
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public decimal RefundedAmount { get; set; }
    public decimal? RefundAmount { get; set; }
    public string? RefundId { get; set; }
    public RefundDto? Refund { get; set; }
    public OrderDto? Order { get; set; }
}

public class CreateOrderResponse : OrderActionResponse
{
    public CreateOrderResponse() { }
    public CreateOrderResponse(Guid correlationId) : base(correlationId) { }
}

public class MyOrdersResponse : BaseResponse
{
    public MyOrdersResponse() { }
    public MyOrdersResponse(Guid correlationId) : base(correlationId) { }
    public List<OrderDto> Orders { get; set; } = new();
}

public class OrderDto
{
    public int OrderId { get; set; }
    public int Id { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public DateTimeOffset OrderDate { get; set; }
    public string Status { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public string FulfilmentStatus { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    public string? PaymentReference { get; set; }
    public decimal Total { get; set; }
    public ShippingAddressDto ShipToAddress { get; set; } = new();
    public List<OrderItemDto> Items { get; set; } = new();
    public PaymentDto Payment { get; set; } = new();
    public List<RefundDto> Refunds { get; set; } = new();

    [JsonPropertyName("paypalOrderId")]
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public decimal? AuthorizedAmount { get; set; }
    public DateTimeOffset? AuthorizedAt { get; set; }
    public DateTimeOffset? AuthorizationCreatedAt { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public int AuthorizationReauthorizationCount { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    [JsonPropertyName("paypalFee")]
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }
    public decimal RefundedAmount { get; set; }
    public DateTimeOffset? FulfilledAt { get; set; }
    public DateTimeOffset? CancelledAt { get; set; }
}

public class PaymentDto
{
    public string Status { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    [JsonPropertyName("paypalOrderId")]
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public decimal? AuthorizedAmount { get; set; }
    public DateTimeOffset? AuthorizedAt { get; set; }
    public DateTimeOffset? AuthorizationCreatedAt { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public int AuthorizationReauthorizationCount { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    [JsonPropertyName("paypalFee")]
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }
    public decimal RefundedAmount { get; set; }
    public List<RefundDto> Refunds { get; set; } = new();
}

public class OrderItemDto
{
    public int CatalogItemId { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public string PictureUri { get; set; } = string.Empty;
    public decimal UnitPrice { get; set; }
    public int Units { get; set; }
    public int Quantity { get; set; }
    public decimal LineTotal { get; set; }
}

public class ShippingAddressDto
{
    public string Street { get; set; } = string.Empty;
    public string City { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public string Country { get; set; } = string.Empty;
    public string ZipCode { get; set; } = string.Empty;
}

public class RefundDto
{
    public string RefundId { get; set; } = string.Empty;
    [JsonPropertyName("paypalRefundId")]
    public string PayPalRefundId { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;
    public string? Note { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public class PaymentMethodDto
{
    public int PaymentMethodId { get; set; }
    public int Id { get; set; }
    public string Brand { get; set; } = string.Empty;
    public string Last4 { get; set; } = string.Empty;
    public string Expiry { get; set; } = string.Empty;
    public string? CardholderName { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public class CreatePaymentMethodResponse : BaseResponse
{
    public CreatePaymentMethodResponse() { }
    public CreatePaymentMethodResponse(Guid correlationId) : base(correlationId) { }
    public int PaymentMethodId { get; set; }
    public int Id { get; set; }
    public string Brand { get; set; } = string.Empty;
    public string Last4 { get; set; } = string.Empty;
    public string Expiry { get; set; } = string.Empty;
    public string? CardholderName { get; set; }
    public PaymentMethodDto? PaymentMethod { get; set; }
}

public class ListPaymentMethodsResponse : BaseResponse
{
    public ListPaymentMethodsResponse() { }
    public ListPaymentMethodsResponse(Guid correlationId) : base(correlationId) { }
    public List<PaymentMethodDto> PaymentMethods { get; set; } = new();
}

public class DeletePaymentMethodResponse : BaseResponse
{
    public DeletePaymentMethodResponse() { }
    public DeletePaymentMethodResponse(Guid correlationId) : base(correlationId) { }
    public int PaymentMethodId { get; set; }
    public bool Deleted { get; set; } = true;
}

public class PayPalTransactionDto
{
    public string? TransactionId { get; set; }
    public string? ReferenceId { get; set; }
    public string? ReferenceIdType { get; set; }
    public string? EventCode { get; set; }
    public string? Status { get; set; }
    public decimal Amount { get; set; }
    public string? Currency { get; set; }
    public decimal? FeeAmount { get; set; }
    public string? FeeCurrency { get; set; }
    public DateTimeOffset? InitiatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
    public string? InvoiceId { get; set; }
    public string? CustomField { get; set; }
    public string? InstrumentType { get; set; }
    public string? InstrumentSubType { get; set; }
    public string? PayerEmail { get; set; }
    public string? PayerName { get; set; }
}

public class ReconciliationMatchDto
{
    [JsonPropertyName("paypalTransaction")]
    public PayPalTransactionDto PayPalTransaction { get; set; } = new();
    public int OrderId { get; set; }
    public OrderDto Order { get; set; } = new();
}

public class ReconciliationResponse : BaseResponse
{
    public ReconciliationResponse() { }
    public ReconciliationResponse(Guid correlationId) : base(correlationId) { }
    public DateTimeOffset From { get; set; }
    public DateTimeOffset To { get; set; }
    [JsonPropertyName("paypalTransactions")]
    public List<PayPalTransactionDto> PayPalTransactions { get; set; } = new();
    public List<ReconciliationMatchDto> Matched { get; set; } = new();
    [JsonPropertyName("unmatchedPaypalTransactions")]
    public List<PayPalTransactionDto> UnmatchedPayPalTransactions { get; set; } = new();
    public List<OrderDto> UnmatchedOrders { get; set; } = new();
    [JsonPropertyName("paypalTransactionCount")]
    public int PayPalTransactionCount { get; set; }
    public int MatchedCount { get; set; }
    [JsonPropertyName("unmatchedPaypalCount")]
    public int UnmatchedPayPalCount { get; set; }
    public int UnmatchedOrderCount { get; set; }
}

public static class PaymentDtoMapper
{
    public static OrderDto ToDto(Order order)
    {
        var refunds = order.Refunds.OrderBy(r => r.CreatedAt).Select(ToDto).ToList();
        var dto = new OrderDto
        {
            OrderId = order.Id,
            Id = order.Id,
            BuyerId = order.BuyerId,
            OrderDate = order.OrderDate,
            Status = order.Status,
            PaymentStatus = order.Status,
            FulfilmentStatus = order.FulfilmentStatus,
            Currency = order.Currency,
            PaymentReference = order.PaymentReference,
            Total = decimal.Round(order.Total(), 2, MidpointRounding.AwayFromZero),
            ShipToAddress = new ShippingAddressDto
            {
                Street = order.ShipToAddress?.Street ?? string.Empty,
                City = order.ShipToAddress?.City ?? string.Empty,
                State = order.ShipToAddress?.State ?? string.Empty,
                Country = order.ShipToAddress?.Country ?? string.Empty,
                ZipCode = order.ShipToAddress?.ZipCode ?? string.Empty
            },
            Items = order.OrderItems.Select(i => new OrderItemDto
            {
                CatalogItemId = i.ItemOrdered?.CatalogItemId ?? 0,
                ProductName = i.ItemOrdered?.ProductName ?? string.Empty,
                PictureUri = i.ItemOrdered?.PictureUri ?? string.Empty,
                UnitPrice = i.UnitPrice,
                Units = i.Units,
                Quantity = i.Units,
                LineTotal = decimal.Round(i.UnitPrice * i.Units, 2, MidpointRounding.AwayFromZero)
            }).ToList(),
            Refunds = refunds,
            PayPalOrderId = order.PayPalOrderId,
            AuthorizationId = order.AuthorizationId,
            AuthorizationStatus = order.AuthorizationStatus,
            AuthorizedAmount = string.IsNullOrWhiteSpace(order.AuthorizationId) ? null : decimal.Round(order.Total(), 2, MidpointRounding.AwayFromZero),
            AuthorizedAt = order.AuthorizedAt,
            AuthorizationCreatedAt = order.AuthorizationCreatedAt,
            AuthorizationExpiresAt = order.AuthorizationExpiresAt,
            AuthorizationReauthorizationCount = order.AuthorizationReauthorizationCount,
            CaptureId = order.CaptureId,
            CaptureStatus = order.CaptureStatus,
            CapturedAmount = order.CapturedAmount,
            PayPalFee = order.PayPalFee,
            NetAmount = order.NetAmount,
            CapturedAt = order.CapturedAt,
            RefundedAmount = order.RefundedAmount,
            FulfilledAt = order.FulfilledAt,
            CancelledAt = order.CancelledAt,
            Payment = new PaymentDto
            {
                Status = order.Status,
                Currency = order.Currency,
                PayPalOrderId = order.PayPalOrderId,
                AuthorizationId = order.AuthorizationId,
                AuthorizationStatus = order.AuthorizationStatus,
                AuthorizedAmount = string.IsNullOrWhiteSpace(order.AuthorizationId) ? null : decimal.Round(order.Total(), 2, MidpointRounding.AwayFromZero),
                AuthorizedAt = order.AuthorizedAt,
                AuthorizationCreatedAt = order.AuthorizationCreatedAt,
                AuthorizationExpiresAt = order.AuthorizationExpiresAt,
                AuthorizationReauthorizationCount = order.AuthorizationReauthorizationCount,
                CaptureId = order.CaptureId,
                CaptureStatus = order.CaptureStatus,
                CapturedAmount = order.CapturedAmount,
                PayPalFee = order.PayPalFee,
                NetAmount = order.NetAmount,
                CapturedAt = order.CapturedAt,
                RefundedAmount = order.RefundedAmount,
                Refunds = refunds
            }
        };

        return dto;
    }

    public static RefundDto ToDto(Refund refund) => new()
    {
        RefundId = refund.PayPalRefundId,
        PayPalRefundId = refund.PayPalRefundId,
        Amount = refund.Amount,
        Currency = refund.Currency,
        Status = refund.Status,
        IdempotencyKey = refund.IdempotencyKey,
        Note = refund.Note,
        CreatedAt = refund.CreatedAt
    };

    public static PaymentMethodDto ToDto(PaymentMethod method) => new()
    {
        PaymentMethodId = method.Id,
        Id = method.Id,
        Brand = method.Brand ?? string.Empty,
        Last4 = method.Last4 ?? string.Empty,
        Expiry = method.Expiry ?? string.Empty,
        CardholderName = method.Alias,
        CreatedAt = method.CreatedAt
    };

    public static PayPalTransactionDto ToDto(PayPalTransaction transaction) => new()
    {
        TransactionId = transaction.TransactionId,
        ReferenceId = transaction.ReferenceId,
        ReferenceIdType = transaction.ReferenceIdType,
        EventCode = transaction.EventCode,
        Status = transaction.Status,
        Amount = transaction.Amount,
        Currency = transaction.Currency,
        FeeAmount = transaction.FeeAmount,
        FeeCurrency = transaction.FeeCurrency,
        InitiatedAt = transaction.InitiatedAt,
        UpdatedAt = transaction.UpdatedAt,
        InvoiceId = transaction.InvoiceId,
        CustomField = transaction.CustomField,
        InstrumentType = transaction.InstrumentType,
        InstrumentSubType = transaction.InstrumentSubType,
        PayerEmail = transaction.PayerEmail,
        PayerName = transaction.PayerName
    };

    public static void PopulateOrderAction(OrderActionResponse response, Order order)
    {
        response.OrderId = order.Id;
        response.Id = order.Id;
        response.Status = order.Status;
        response.PaymentStatus = order.Status;
        response.FulfilmentStatus = order.FulfilmentStatus;
        response.PayPalOrderId = order.PayPalOrderId;
        response.AuthorizationId = order.AuthorizationId;
        response.AuthorizationStatus = order.AuthorizationStatus;
        response.AuthorizedAmount = string.IsNullOrWhiteSpace(order.AuthorizationId) ? null : decimal.Round(order.Total(), 2, MidpointRounding.AwayFromZero);
        response.CaptureId = order.CaptureId;
        response.CaptureStatus = order.CaptureStatus;
        response.CapturedAmount = order.CapturedAmount;
        response.PayPalFee = order.PayPalFee;
        response.NetAmount = order.NetAmount;
        response.RefundedAmount = order.RefundedAmount;
        response.Order = ToDto(order);
    }
}


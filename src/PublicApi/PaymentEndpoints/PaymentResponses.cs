using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.eShopWeb.ApplicationCore.Models;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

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
    public int RefundId { get; set; }
    public string PayPalRefundId { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string? Reason { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public class OrderResponse : BaseResponse
{
    public OrderResponse() { }
    public OrderResponse(Guid correlationId) : base(correlationId) { }

    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public DateTimeOffset OrderDate { get; set; }
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public string FulfillmentStatus { get; set; } = string.Empty;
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
    public decimal RefundableAmount { get; set; }
    public List<OrderItemDto> Items { get; set; } = new();
    public List<RefundDto> Refunds { get; set; } = new();

    public static OrderResponse FromSummary(OrderSummary summary, Guid correlationId)
    {
        return new OrderResponse(correlationId)
        {
            OrderId = summary.OrderId,
            BuyerId = summary.BuyerId,
            OrderDate = summary.OrderDate,
            Total = summary.Total,
            Currency = summary.Currency,
            PaymentStatus = summary.PaymentStatus,
            FulfillmentStatus = summary.FulfillmentStatus,
            PayPalOrderId = summary.PayPalOrderId,
            AuthorizationId = summary.AuthorizationId,
            AuthorizationStatus = summary.AuthorizationStatus,
            AuthorizationExpiresAt = summary.AuthorizationExpiresAt,
            CaptureId = summary.CaptureId,
            CaptureStatus = summary.CaptureStatus,
            CapturedAmount = summary.CapturedAmount,
            PayPalFee = summary.PayPalFee,
            NetAmount = summary.NetAmount,
            RefundedAmount = summary.RefundedAmount,
            RefundableAmount = summary.RefundableAmount,
            Items = summary.Items.Select(i => new OrderItemDto
            {
                CatalogItemId = i.CatalogItemId,
                ProductName = i.ProductName,
                UnitPrice = i.UnitPrice,
                Quantity = i.Quantity,
                LineTotal = i.LineTotal
            }).ToList(),
            Refunds = summary.Refunds.Select(r => new RefundDto
            {
                RefundId = r.RefundId,
                PayPalRefundId = r.PayPalRefundId,
                Amount = r.Amount,
                Currency = r.Currency,
                Status = r.Status,
                Reason = r.Reason,
                CreatedAt = r.CreatedAt
            }).ToList()
        };
    }
}

public class MyOrdersResponse : BaseResponse
{
    public MyOrdersResponse() { }
    public MyOrdersResponse(Guid correlationId) : base(correlationId) { }
    public List<OrderResponse> Orders { get; set; } = new();
}

public class RefundOrderResponse : BaseResponse
{
    public RefundOrderResponse() { }
    public RefundOrderResponse(Guid correlationId) : base(correlationId) { }

    public int RefundId { get; set; }
    public string PayPalRefundId { get; set; } = string.Empty;
    public int OrderId { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public decimal RefundedTotal { get; set; }
    public decimal RemainingRefundable { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    public static RefundOrderResponse FromResult(RefundResult result, Guid correlationId)
    {
        return new RefundOrderResponse(correlationId)
        {
            RefundId = result.RefundId,
            PayPalRefundId = result.PayPalRefundId,
            OrderId = result.OrderId,
            Amount = result.Amount,
            Currency = result.Currency,
            Status = result.Status,
            PaymentStatus = result.PaymentStatus,
            RefundedTotal = result.RefundedTotal,
            RemainingRefundable = result.RemainingRefundable,
            CreatedAt = result.CreatedAt
        };
    }
}

public class SavedCardDto
{
    public int PaymentMethodId { get; set; }
    public string? Brand { get; set; }
    public string? Last4 { get; set; }
    public string? Expiry { get; set; }
    public string? CardholderName { get; set; }
    public string? Alias { get; set; }
    public string? MaskedCard { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public class SavePaymentMethodResponse : BaseResponse
{
    public SavePaymentMethodResponse() { }
    public SavePaymentMethodResponse(Guid correlationId) : base(correlationId) { }

    public int PaymentMethodId { get; set; }
    public string? Brand { get; set; }
    public string? Last4 { get; set; }
    public string? Expiry { get; set; }
    public string? CardholderName { get; set; }
    public string? Alias { get; set; }
    public string? MaskedCard { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    public static SavePaymentMethodResponse FromSummary(SavedCardSummary summary, Guid correlationId)
    {
        return new SavePaymentMethodResponse(correlationId)
        {
            PaymentMethodId = summary.PaymentMethodId,
            Brand = summary.Brand,
            Last4 = summary.Last4,
            Expiry = summary.Expiry,
            CardholderName = summary.CardholderName,
            Alias = summary.Alias,
            MaskedCard = string.IsNullOrWhiteSpace(summary.Last4) ? null : $"**** **** **** {summary.Last4}",
            CreatedAt = summary.CreatedAt
        };
    }
}

public class ListPaymentMethodsResponse : BaseResponse
{
    public ListPaymentMethodsResponse() { }
    public ListPaymentMethodsResponse(Guid correlationId) : base(correlationId) { }
    public List<SavedCardDto> PaymentMethods { get; set; } = new();
}

public class DeletePaymentMethodResponse : BaseResponse
{
    public DeletePaymentMethodResponse() { }
    public DeletePaymentMethodResponse(Guid correlationId) : base(correlationId) { }
    public int PaymentMethodId { get; set; }
    public bool Deleted { get; set; }
    public string Status { get; set; } = "Deleted";
}

public class ReconciliationResponse : BaseResponse
{
    public ReconciliationResponse() { }
    public ReconciliationResponse(Guid correlationId) : base(correlationId) { }

    public DateTimeOffset From { get; set; }
    public DateTimeOffset To { get; set; }
    public ReconciliationSummary Summary { get; set; } = new();
    public List<ReconciliationTransaction> Transactions { get; set; } = new();
    public List<ReconciliationOrder> Orders { get; set; } = new();

    public static ReconciliationResponse FromResult(ReconciliationResult result, Guid correlationId)
    {
        return new ReconciliationResponse(correlationId)
        {
            From = result.From,
            To = result.To,
            Summary = result.Summary,
            Transactions = result.Transactions,
            Orders = result.Orders
        };
    }
}

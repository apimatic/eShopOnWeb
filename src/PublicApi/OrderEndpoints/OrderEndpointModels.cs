using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class CreateOrderItemRequest
{
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int CatalogItemId { get; set; }

    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int? Quantity { get; set; }
}

public class CreateOrderRequest : BaseRequest
{
    public List<CreateOrderItemRequest>? Items { get; set; }
    public List<CreateOrderItemRequest>? CatalogItems { get; set; }
    public List<CreateOrderItemRequest>? OrderItems { get; set; }
    public AddressRequest? ShippingAddress { get; set; }
    public AddressRequest? Shipping { get; set; }

    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int? CatalogItemId { get; set; }

    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int? Quantity { get; set; }

    public IReadOnlyList<OrderLineInput> ResolveItems()
    {
        var source = Items ?? CatalogItems ?? OrderItems;
        if (source is not null)
        {
            return source.Select(item => new OrderLineInput
            {
                CatalogItemId = item.CatalogItemId,
                Quantity = item.Quantity ?? 1
            }).ToList();
        }

        if (CatalogItemId.HasValue)
        {
            return new List<OrderLineInput>
            {
                new()
                {
                    CatalogItemId = CatalogItemId.Value,
                    Quantity = Quantity ?? 1
                }
            };
        }

        return Array.Empty<OrderLineInput>();
    }

    public AddressInput? ResolveAddress()
    {
        return (ShippingAddress ?? Shipping)?.ToDomain();
    }
}

public class PayOrderRequest : CardDetailsRequest
{
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int? PaymentMethodId { get; set; }

    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int? SavedCardId { get; set; }

    public CardDetailsRequest? Card { get; set; }

    public int? ResolvePaymentMethodId() => PaymentMethodId ?? SavedCardId;

    public CardDetailsRequest? ResolveCard()
    {
        if (Card is not null)
        {
            return Card;
        }

        return HasCardFields() ? this : null;
    }
}

public class RefundOrderRequest : BaseRequest
{
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public decimal? Amount { get; set; }

    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public decimal? RefundAmount { get; set; }

    public decimal? ResolveAmount() => Amount ?? RefundAmount;

    public string? IdempotencyKey { get; set; }
    public string? Note { get; set; }
    public string? Reason { get; set; }
}

public class OrderItemResponse
{
    public int CatalogItemId { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public decimal UnitPrice { get; set; }
    public int Quantity { get; set; }
    public decimal LineTotal { get; set; }
}

public class PaymentRefundResponse
{
    public string RefundId { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;
    public string? Note { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public class OrderPaymentResponse
{
    public string Currency { get; set; } = string.Empty;
    public string PayPalOrderId { get; set; } = string.Empty;
    public string AuthorizationId { get; set; } = string.Empty;
    public string AuthorizationStatus { get; set; } = string.Empty;
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public decimal AuthorizedAmount { get; set; }
    public string? PaymentMethodReference { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal CapturedAmount { get; set; }
    public decimal PayPalFee { get; set; }
    public decimal NetAmount { get; set; }
    public decimal RefundedAmount { get; set; }
    public string? VoidStatus { get; set; }
    public DateTimeOffset? VoidedAt { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }
    public List<PaymentRefundResponse> Refunds { get; set; } = new();
}

public class OrderResponse : BaseResponse
{
    public OrderResponse()
    {
    }

    public OrderResponse(Guid correlationId) : base(correlationId)
    {
    }

    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public DateTimeOffset OrderDate { get; set; }
    public string Status { get; set; } = string.Empty;
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public List<OrderItemResponse> Items { get; set; } = new();
    public OrderPaymentResponse? Payment { get; set; }

    public static OrderResponse From(OrderResult result, Guid? correlationId = null)
    {
        var response = correlationId.HasValue ? new OrderResponse(correlationId.Value) : new OrderResponse();
        response.OrderId = result.OrderId;
        response.BuyerId = result.BuyerId;
        response.OrderDate = result.OrderDate;
        response.Status = result.Status;
        response.Total = result.Total;
        response.Currency = result.Currency;
        response.Items = result.Items.Select(i => new OrderItemResponse
        {
            CatalogItemId = i.CatalogItemId,
            ProductName = i.ProductName,
            UnitPrice = i.UnitPrice,
            Quantity = i.Quantity,
            LineTotal = i.LineTotal
        }).ToList();

        if (result.Payment is not null)
        {
            response.Payment = new OrderPaymentResponse
            {
                Currency = result.Payment.Currency,
                PayPalOrderId = result.Payment.PayPalOrderId,
                AuthorizationId = result.Payment.AuthorizationId,
                AuthorizationStatus = result.Payment.AuthorizationStatus,
                AuthorizationExpiresAt = result.Payment.AuthorizationExpiresAt,
                AuthorizedAmount = result.Payment.AuthorizedAmount,
                PaymentMethodReference = result.Payment.PaymentMethodReference,
                CaptureId = result.Payment.CaptureId,
                CaptureStatus = result.Payment.CaptureStatus,
                CapturedAmount = result.Payment.CapturedAmount,
                PayPalFee = result.Payment.PayPalFee,
                NetAmount = result.Payment.NetAmount,
                RefundedAmount = result.Payment.RefundedAmount,
                VoidStatus = result.Payment.VoidStatus,
                VoidedAt = result.Payment.VoidedAt,
                CapturedAt = result.Payment.CapturedAt,
                Refunds = result.Payment.Refunds.Select(r => new PaymentRefundResponse
                {
                    RefundId = r.RefundId,
                    Amount = r.Amount,
                    Currency = r.Currency,
                    Status = r.Status,
                    IdempotencyKey = r.IdempotencyKey,
                    Note = r.Note,
                    CreatedAt = r.CreatedAt
                }).ToList()
            };
        }

        return response;
    }
}

public class MyOrdersResponse : BaseResponse
{
    public MyOrdersResponse()
    {
    }

    public MyOrdersResponse(Guid correlationId) : base(correlationId)
    {
    }

    public List<OrderResponse> Orders { get; set; } = new();
}

public class RefundOrderResponse : BaseResponse
{
    public RefundOrderResponse()
    {
    }

    public RefundOrderResponse(Guid correlationId) : base(correlationId)
    {
    }

    public int OrderId { get; set; }
    public string RefundId { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public decimal TotalRefundedAmount { get; set; }
}

public class ReconciliationResponse : BaseResponse
{
    public ReconciliationResponse()
    {
    }

    public ReconciliationResponse(Guid correlationId) : base(correlationId)
    {
    }

    public DateTimeOffset From { get; set; }
    public DateTimeOffset To { get; set; }
    public string Currency { get; set; } = string.Empty;
    public List<ReconciliationPayPalTransaction> PayPalTransactions { get; set; } = new();
    public List<ReconciliationOrder> Orders { get; set; } = new();
    public List<ReconciliationMatch> Matched { get; set; } = new();
    public List<ReconciliationPayPalTransaction> UnmatchedPayPalTransactions { get; set; } = new();
    public List<ReconciliationOrder> UnmatchedOrders { get; set; } = new();
}

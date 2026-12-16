using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.PublicApi.Payments;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class OrderItemInput
{
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int CatalogItemId { get; set; }

    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int Id { get; set; }

    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int ProductId { get; set; }

    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int Quantity { get; set; } = 1;

    public int ResolveCatalogItemId() => CatalogItemId != 0 ? CatalogItemId : (Id != 0 ? Id : ProductId);
}

public class ShippingAddressInput
{
    public string? Street { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? AdminArea2 { get; set; }
    public string? State { get; set; }
    public string? AdminArea1 { get; set; }
    public string? Country { get; set; }
    public string? CountryCode { get; set; }
    public string? ZipCode { get; set; }
    public string? PostalCode { get; set; }
    public string? Zip { get; set; }

    public ShippingAddressCommand ToCommand()
    {
        return new ShippingAddressCommand
        {
            Street = FirstNonEmpty(AddressLine1, Street),
            City = FirstNonEmpty(AdminArea2, City),
            State = FirstNonEmpty(AdminArea1, State),
            Country = FirstNonEmpty(CountryCode, Country),
            ZipCode = FirstNonEmpty(PostalCode, ZipCode, Zip)
        };
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        return values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
    }
}

public class CreateOrderRequest : BaseRequest
{
    public List<OrderItemInput>? Items { get; set; }
    public List<OrderItemInput>? CatalogItems { get; set; }
    public List<OrderItemInput>? OrderItems { get; set; }
    public ShippingAddressInput? ShippingAddress { get; set; }

    public List<OrderItemInput> ResolveItems()
    {
        if (Items is { Count: > 0 })
        {
            return Items;
        }
        if (OrderItems is { Count: > 0 })
        {
            return OrderItems;
        }
        return CatalogItems ?? new List<OrderItemInput>();
    }
}

public class CreateOrderResponse : BaseResponse
{
    public CreateOrderResponse(Guid correlationId) : base(correlationId) { }
    public CreateOrderResponse() { }

    public int OrderId { get; set; }
    public string PaymentStatus { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public OrderDto Order { get; set; } = new();
}

public class PayOrderRequest : CardRequestBase
{
    public int OrderId { get; set; }

    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int? PaymentMethodId { get; set; }

    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int? SavedPaymentMethodId { get; set; }

    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int? SavedCardId { get; set; }

    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int? CardId { get; set; }

    public string? IdempotencyKey { get; set; }

    public int? ResolvePaymentMethodId() => PaymentMethodId ?? SavedPaymentMethodId ?? SavedCardId ?? CardId;
}

public class PayOrderResponse : BaseResponse
{
    public PayOrderResponse(Guid correlationId) : base(correlationId) { }
    public PayOrderResponse() { }

    public int OrderId { get; set; }
    public string PaymentStatus { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public OrderDto Order { get; set; } = new();
}

public class OrderIdRequest : BaseRequest
{
    public int OrderId { get; set; }
}

public class FulfilOrderResponse : BaseResponse
{
    public FulfilOrderResponse(Guid correlationId) : base(correlationId) { }
    public FulfilOrderResponse() { }

    public int OrderId { get; set; }
    public string PaymentStatus { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public OrderDto Order { get; set; } = new();
}

public class CancelOrderResponse : BaseResponse
{
    public CancelOrderResponse(Guid correlationId) : base(correlationId) { }
    public CancelOrderResponse() { }

    public int OrderId { get; set; }
    public string PaymentStatus { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? CancelledAt { get; set; }
    public OrderDto Order { get; set; } = new();
}

public class RefundOrderRequest : BaseRequest
{
    public int OrderId { get; set; }

    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public decimal? Amount { get; set; }

    public string? IdempotencyKey { get; set; }
    public string? Note { get; set; }
}

public class RefundOrderResponse : BaseResponse
{
    public RefundOrderResponse(Guid correlationId) : base(correlationId) { }
    public RefundOrderResponse() { }

    public string RefundId { get; set; } = string.Empty;
    public int RefundRecordId { get; set; }
    public int OrderId { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public decimal RefundedAmount { get; set; }
    public decimal RemainingRefundableAmount { get; set; }
    public string PaymentStatus { get; set; } = string.Empty;
    public RefundDto Refund { get; set; } = new();
    public OrderDto Order { get; set; } = new();
}

public class MyOrdersRequest : BaseRequest
{
}

public class MyOrdersResponse : BaseResponse
{
    public MyOrdersResponse(Guid correlationId) : base(correlationId) { }
    public MyOrdersResponse() { }

    public List<OrderDto> Orders { get; set; } = new();
}

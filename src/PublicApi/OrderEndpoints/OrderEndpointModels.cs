using System.Collections.Generic;
using Microsoft.eShopWeb.Infrastructure.Payments;
using Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class CreateOrderRequest
{
    public List<CreateOrderItemRequest>? Items { get; set; }
    public int? CatalogItemId { get; set; }
    public int? ItemId { get; set; }
    public int? Quantity { get; set; }
    public CreateShippingAddressRequest? ShippingAddress { get; set; }
}

public class CreateOrderItemRequest
{
    public int CatalogItemId { get; set; }
    public int Quantity { get; set; }
}

public class CreateShippingAddressRequest
{
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? ZipCode { get; set; }
    public string? Zip { get; set; }
}

public class PayOrderRequest : CardRequest
{
    public int? PaymentMethodId { get; set; }
    public int? SavedPaymentMethodId { get; set; }
    public int? SavedCardId { get; set; }
    public CardRequest? Card { get; set; }
}

public class RefundOrderRequest
{
    public decimal? Amount { get; set; }
    public string? IdempotencyKey { get; set; }
    public string? Key { get; set; }
    public string? Reason { get; set; }
    public string? NoteToPayer { get; set; }
}

public class MyOrdersResponse
{
    public List<OrderDto> Orders { get; set; } = new();
    public int Count => Orders.Count;
}

public class PaymentMethodListResponse
{
    public List<SavedCardDto> PaymentMethods { get; set; } = new();
    public int Count => PaymentMethods.Count;
}


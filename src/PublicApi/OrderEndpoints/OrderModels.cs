using System.Collections.Generic;
using System.Text.Json.Serialization;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class CreateOrderRequest : BaseRequest
{
    public List<CreateOrderItemRequest>? Items { get; set; }
    public List<CreateOrderItemRequest>? OrderItems { get; set; }
    public ShippingAddressRequest? ShippingAddress { get; set; }

    [JsonIgnore]
    public string BuyerId { get; set; } = string.Empty;
}

public class CreateOrderItemRequest
{
    public int CatalogItemId { get; set; }
    public int Quantity { get; set; }
}

public class ShippingAddressRequest
{
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? ZipCode { get; set; }
}

public class PayOrderRequest : CardDetailsRequest
{
    public CardDetailsRequest? Card { get; set; }
    public int? PaymentMethodId { get; set; }
    public int? SavedPaymentMethodId { get; set; }

    [JsonIgnore]
    public int OrderId { get; set; }

    [JsonIgnore]
    public string BuyerId { get; set; } = string.Empty;

    public int? ResolvePaymentMethodId()
    {
        return PaymentMethodId ?? SavedPaymentMethodId;
    }

    public PayPalCardDetails? ResolveCard()
    {
        if (Card is not null && Card.HasCardData())
        {
            return Card.ToPayPalCardDetails();
        }

        return ToPayPalCardDetails();
    }
}

public class OrderActionRequest
{
    [JsonIgnore]
    public int OrderId { get; set; }
}

public class RefundOrderRequest : BaseRequest
{
    public decimal? Amount { get; set; }
    public string? IdempotencyKey { get; set; }
    public string? Key { get; set; }
    public string? Note { get; set; }
    public string? NoteToPayer { get; set; }

    [JsonIgnore]
    public int OrderId { get; set; }

    public string ResolveIdempotencyKey()
    {
        return IdempotencyKey ?? Key ?? string.Empty;
    }

    public string? ResolveNote()
    {
        return Note ?? NoteToPayer;
    }
}

public class MyOrdersRequest
{
    [JsonIgnore]
    public string BuyerId { get; set; } = string.Empty;
}

public class MyOrdersResponse
{
    public List<OrderResult> Orders { get; set; } = new();
}

public class RefundOrderResponse : RefundResult
{
}

public class FulfilOrderResponse : OrderResult
{
}

public class CancelOrderResponse : OrderResult
{
}

using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class AddressRequest
{
    public string? Street { get; set; }
    public string? AddressLine1 { get; set; }
    public string? Line1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? Line2 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Region { get; set; }
    public string? Country { get; set; }
    public string? CountryCode { get; set; }
    public string? ZipCode { get; set; }
    public string? PostalCode { get; set; }
    public string? Zip { get; set; }
}

public class CardDetailsRequest : BaseRequest
{
    public string? Name { get; set; }
    public string? CardholderName { get; set; }
    public string? Number { get; set; }
    public string? CardNumber { get; set; }
    public string? Pan { get; set; }
    public string? Expiry { get; set; }
    public string? Expiration { get; set; }
    public string? ExpiryDate { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvv { get; set; }
    public string? Cvc { get; set; }
    public AddressRequest? BillingAddress { get; set; }
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? ZipCode { get; set; }
    public string? CountryCode { get; set; }
}

public class SavePaymentMethodRequest : CardDetailsRequest
{
    [JsonIgnore]
    public string? BuyerId { get; set; }

    public CardDetailsRequest? Card { get; set; }
}

public class PayOrderRequest : CardDetailsRequest
{
    [JsonIgnore]
    public int OrderId { get; set; }

    [JsonIgnore]
    public string? BuyerId { get; set; }

    public int? PaymentMethodId { get; set; }
    public int? SavedCardId { get; set; }
    public int? SavedPaymentMethodId { get; set; }
    public CardDetailsRequest? Card { get; set; }
}

public class OrderItemRequest
{
    public int? CatalogItemId { get; set; }
    public int? ProductId { get; set; }
    public int? ItemId { get; set; }
    public int? Id { get; set; }
    public int? Quantity { get; set; }
    public int? Units { get; set; }
    public int? Qty { get; set; }
}

public class CreateOrderRequest : BaseRequest
{
    [JsonIgnore]
    public string? BuyerId { get; set; }

    public List<OrderItemRequest>? Items { get; set; }
    public List<OrderItemRequest>? BasketItems { get; set; }
    public List<OrderItemRequest>? OrderItems { get; set; }
    public AddressRequest? ShipToAddress { get; set; }
    public AddressRequest? ShippingAddress { get; set; }

    public int? CatalogItemId { get; set; }
    public int? ProductId { get; set; }
    public int? Quantity { get; set; }
    public int? Units { get; set; }
}

public class RefundOrderRequest : BaseRequest
{
    [JsonIgnore]
    public int OrderId { get; set; }

    [JsonIgnore]
    public string? BuyerId { get; set; }

    [JsonIgnore]
    public string? HeaderIdempotencyKey { get; set; }

    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public decimal? Amount { get; set; }

    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public decimal? RefundAmount { get; set; }

    public string? IdempotencyKey { get; set; }
    public string? NoteToPayer { get; set; }
    public string? Reason { get; set; }
}

public class FulfilOrderRequest : BaseRequest
{
    [JsonIgnore]
    public int OrderId { get; set; }
}

public class CancelOrderRequest : BaseRequest
{
    [JsonIgnore]
    public int OrderId { get; set; }
}

public class ListPaymentMethodsRequest : BaseRequest
{
    [JsonIgnore]
    public string? BuyerId { get; set; }
}

public class DeletePaymentMethodRequest : BaseRequest
{
    [JsonIgnore]
    public int PaymentMethodId { get; set; }

    [JsonIgnore]
    public string? BuyerId { get; set; }
}

public class MyOrdersRequest : BaseRequest
{
    [JsonIgnore]
    public string? BuyerId { get; set; }
}

public class ReconciliationRequest : BaseRequest
{
    public string? From { get; set; }
    public string? To { get; set; }
}

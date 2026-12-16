using System.Collections.Generic;
using System.Text.Json;

namespace Microsoft.eShopWeb.PublicApi.OrderPaymentEndpoints;

public class ShippingAddressRequest
{
    public string? Street { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? CountryCode { get; set; }
    public string? ZipCode { get; set; }
    public string? PostalCode { get; set; }
}

public class CardPaymentRequest
{
    public string? Number { get; set; }
    public string? CardNumber { get; set; }
    public string? Expiry { get; set; }
    public string? ExpiryDate { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvv { get; set; }
    public string? Cvc { get; set; }
    public string? Name { get; set; }
    public string? CardholderName { get; set; }
    public ShippingAddressRequest? BillingAddress { get; set; }
}

public class OrderItemRequest
{
    public int CatalogItemId { get; set; }
    public int? Id { get; set; }
    public int Quantity { get; set; } = 1;
}

public class CreateOrderRequest : BaseRequest
{
    public List<OrderItemRequest>? Items { get; set; }
    public List<OrderItemRequest>? OrderItems { get; set; }
    public List<OrderItemRequest>? CatalogItems { get; set; }
    public ShippingAddressRequest? ShippingAddress { get; set; }
    public ShippingAddressRequest? ShipToAddress { get; set; }
}

public class PayOrderRequest : BaseRequest
{
    public CardPaymentRequest? Card { get; set; }
    public JsonElement? PaymentMethodId { get; set; }
    public JsonElement? SavedPaymentMethodId { get; set; }

    public string? CardNumber { get; set; }
    public string? Number { get; set; }
    public string? Expiry { get; set; }
    public string? ExpiryDate { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvv { get; set; }
    public string? Cvc { get; set; }
    public string? Name { get; set; }
    public string? CardholderName { get; set; }
    public ShippingAddressRequest? BillingAddress { get; set; }
}

public class RefundOrderRequest : BaseRequest
{
    public decimal? Amount { get; set; }
    public string? IdempotencyKey { get; set; }
    public string? Key { get; set; }
    public string? Note { get; set; }
    public string? Reason { get; set; }
    public string? NoteToPayer { get; set; }
}

public class CreatePaymentMethodRequest : BaseRequest
{
    public string? Alias { get; set; }
    public string? Label { get; set; }
    public CardPaymentRequest? Card { get; set; }
    public string? CardNumber { get; set; }
    public string? Number { get; set; }
    public string? Expiry { get; set; }
    public string? ExpiryDate { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvv { get; set; }
    public string? Cvc { get; set; }
    public string? Name { get; set; }
    public string? CardholderName { get; set; }
    public ShippingAddressRequest? BillingAddress { get; set; }
}

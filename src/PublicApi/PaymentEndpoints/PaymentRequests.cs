using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class CreateOrderRequest : BaseRequest
{
    public List<OrderItemRequest>? Items { get; set; }
    public List<OrderItemRequest>? BasketItems { get; set; }
    public List<OrderItemRequest>? OrderItems { get; set; }
    public List<OrderItemRequest>? CatalogItems { get; set; }
    public List<OrderItemRequest>? Lines { get; set; }
    public List<int>? CatalogItemIds { get; set; }
    public List<int>? Quantities { get; set; }
    public int? CatalogItemId { get; set; }
    public int? Quantity { get; set; }
    public ShippingAddressRequest? ShippingAddress { get; set; }
    public ShippingAddressRequest? ShipToAddress { get; set; }
    public ShippingAddressRequest? Address { get; set; }
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? ZipCode { get; set; }
    public string? Zip { get; set; }
    public string? PostalCode { get; set; }
    public string? ShippingStreet { get; set; }
    public string? ShippingCity { get; set; }
    public string? ShippingState { get; set; }
    public string? ShippingCountry { get; set; }
    public string? ShippingZipCode { get; set; }
    public string? ShippingPostalCode { get; set; }
}

public class OrderItemRequest
{
    public int CatalogItemId { get; set; }
    public int? ItemId { get; set; }
    public int? ProductId { get; set; }
    public int? Id { get; set; }
    public int Quantity { get; set; }
    public int? Units { get; set; }
    public int? Qty { get; set; }
}

public class ShippingAddressRequest
{
    public string? Street { get; set; }
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    [JsonPropertyName("address_line_1")]
    public string? AddressLine1Snake { get; set; }
    [JsonPropertyName("address_line_2")]
    public string? AddressLine2Snake { get; set; }
    public string? City { get; set; }
    [JsonPropertyName("admin_area_2")]
    public string? CitySnake { get; set; }
    public string? State { get; set; }
    [JsonPropertyName("admin_area_1")]
    public string? StateSnake { get; set; }
    public string? Country { get; set; }
    public string? CountryCode { get; set; }
    [JsonPropertyName("country_code")]
    public string? CountryCodeSnake { get; set; }
    public string? ZipCode { get; set; }
    public string? Zip { get; set; }
    public string? PostalCode { get; set; }
    [JsonPropertyName("postal_code")]
    public string? PostalCodeSnake { get; set; }
}

public class CardDetailsRequest
{
    public string? Number { get; set; }
    public string? CardNumber { get; set; }
    [JsonPropertyName("card_number")]
    public string? CardNumberSnake { get; set; }
    public string? Expiry { get; set; }
    public string? ExpiryDate { get; set; }
    public string? Expiration { get; set; }
    [JsonPropertyName("expiry_date")]
    public string? ExpiryDateSnake { get; set; }
    public int? ExpiryMonth { get; set; }
    public int? ExpiryYear { get; set; }
    public string? Cvv { get; set; }
    public string? Cvc { get; set; }
    public string? SecurityCode { get; set; }
    [JsonPropertyName("security_code")]
    public string? SecurityCodeSnake { get; set; }
    public string? Name { get; set; }
    public string? CardholderName { get; set; }
    [JsonPropertyName("cardholder_name")]
    public string? CardholderNameSnake { get; set; }
    public ShippingAddressRequest? BillingAddress { get; set; }
    [JsonPropertyName("billing_address")]
    public ShippingAddressRequest? BillingAddressSnake { get; set; }
    public ShippingAddressRequest? Address { get; set; }
}

public class PayOrderRequest : CardDetailsRequest
{
    public JsonElement? PaymentMethodId { get; set; }
    public JsonElement? SavedPaymentMethodId { get; set; }
    public JsonElement? SavedCardId { get; set; }
    public JsonElement? CardId { get; set; }
    public CardDetailsRequest? Card { get; set; }
    public CardDetailsRequest? CardDetails { get; set; }
    public CardDetailsRequest? PaymentCard { get; set; }
}

public class SavePaymentMethodRequest : CardDetailsRequest
{
    public CardDetailsRequest? Card { get; set; }
    public CardDetailsRequest? CardDetails { get; set; }
    public CardDetailsRequest? PaymentCard { get; set; }
    public string? Alias { get; set; }
}

public class RefundOrderRequest : BaseRequest
{
    public JsonElement? Amount { get; set; }
    public JsonElement? RefundAmount { get; set; }
    public string? IdempotencyKey { get; set; }
    public string? Key { get; set; }
    public string? Reason { get; set; }
    public string? NoteToPayer { get; set; }
}

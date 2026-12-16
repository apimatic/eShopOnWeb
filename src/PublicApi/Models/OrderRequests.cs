using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.Models;

public class CreateOrderRequest : BaseRequest
{
    public List<CreateOrderItemRequest> Items { get; set; } = new();
    public List<CreateOrderItemRequest>? OrderItems { get; set; }
    public ShippingAddressRequest? ShippingAddress { get; set; }
    public ShippingAddressRequest? ShipToAddress { get; set; }

    [JsonPropertyName("order_items")]
    public List<CreateOrderItemRequest>? OrderItemsSnake { get; set; }

    [JsonPropertyName("shipping_address")]
    public ShippingAddressRequest? ShippingAddressSnake { get; set; }

    [JsonPropertyName("ship_to_address")]
    public ShippingAddressRequest? ShipToAddressSnake { get; set; }
}

public class CreateOrderItemRequest
{
    public int CatalogItemId { get; set; }
    public int Quantity { get; set; }
    public int Units { get; set; }
    public int ProductId { get; set; }
    public int Id { get; set; }
    public int Qty { get; set; }

    [JsonPropertyName("catalog_item_id")]
    public int CatalogItemIdSnake { get; set; }

    [JsonPropertyName("product_id")]
    public int ProductIdSnake { get; set; }

    [JsonPropertyName("unit_price")]
    public decimal? UnitPrice { get; set; }
}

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

    [JsonPropertyName("address_line_1")]
    public string? AddressLine1Snake { get; set; }

    [JsonPropertyName("country_code")]
    public string? CountryCodeSnake { get; set; }

    [JsonPropertyName("zip_code")]
    public string? ZipCodeSnake { get; set; }

    [JsonPropertyName("postal_code")]
    public string? PostalCodeSnake { get; set; }
}

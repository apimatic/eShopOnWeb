using System.Collections.Generic;
using System.Text.Json.Serialization;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class ShippingAddressRequest
{
    public string? Street { get; set; }
    public string? AddressLine1 { get; set; }
    [JsonPropertyName("address_line_1")]
    public string? AddressLine1Snake { get; set; }
    public string? Line1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? CountryCode { get; set; }
    [JsonPropertyName("country_code")]
    public string? CountryCodeSnake { get; set; }
    public string? ZipCode { get; set; }
    [JsonPropertyName("zip_code")]
    public string? ZipCodeSnake { get; set; }
    public string? PostalCode { get; set; }
    [JsonPropertyName("postal_code")]
    public string? PostalCodeSnake { get; set; }
    public string? Zip { get; set; }

    public Address ToAddress()
    {
        var street = FirstNonEmpty(Street, AddressLine1, AddressLine1Snake, Line1) ?? "1 Main St";
        var city = FirstNonEmpty(City) ?? "San Jose";
        var state = FirstNonEmpty(State) ?? "CA";
        var country = FirstNonEmpty(Country, CountryCode, CountryCodeSnake) ?? "US";
        var zip = FirstNonEmpty(ZipCode, ZipCodeSnake, PostalCode, PostalCodeSnake, Zip) ?? "95131";
        return new Address(street, city, state, country, zip);
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }
        return null;
    }
}

public class CreateOrderItemRequest
{
    public int? CatalogItemId { get; set; }
    [JsonPropertyName("catalog_item_id")]
    public int? CatalogItemIdSnake { get; set; }
    public int? ProductId { get; set; }
    [JsonPropertyName("product_id")]
    public int? ProductIdSnake { get; set; }
    public int? ItemId { get; set; }
    public int? Quantity { get; set; }
    public int? Units { get; set; }
}

public class CreateOrderRequest : BaseRequest
{
    public List<CreateOrderItemRequest>? Items { get; set; }
    public List<CreateOrderItemRequest>? OrderItems { get; set; }
    [JsonPropertyName("order_items")]
    public List<CreateOrderItemRequest>? OrderItemsSnake { get; set; }
    public int? CatalogItemId { get; set; }
    [JsonPropertyName("catalog_item_id")]
    public int? CatalogItemIdSnake { get; set; }
    public int? ProductId { get; set; }
    [JsonPropertyName("product_id")]
    public int? ProductIdSnake { get; set; }
    public int? Quantity { get; set; }
    public int? Units { get; set; }
    public ShippingAddressRequest? ShippingAddress { get; set; }
    [JsonPropertyName("shipping_address")]
    public ShippingAddressRequest? ShippingAddressSnake { get; set; }
    public ShippingAddressRequest? ShipToAddress { get; set; }
    [JsonPropertyName("ship_to_address")]
    public ShippingAddressRequest? ShipToAddressSnake { get; set; }

    public IReadOnlyList<OrderItemRequest> ResolveItems()
    {
        var source = Items ?? OrderItems ?? OrderItemsSnake;
        var resolved = new List<OrderItemRequest>();

        if (source != null)
        {
            foreach (var item in source)
            {
                var catalogItemId = item.CatalogItemId ?? item.CatalogItemIdSnake ?? item.ProductId ?? item.ProductIdSnake ?? item.ItemId ?? 0;
                var quantity = item.Quantity ?? item.Units ?? 1;
                resolved.Add(new OrderItemRequest { CatalogItemId = catalogItemId, Quantity = quantity });
            }
        }
        else if (CatalogItemId.HasValue || CatalogItemIdSnake.HasValue || ProductId.HasValue || ProductIdSnake.HasValue)
        {
            resolved.Add(new OrderItemRequest
            {
                CatalogItemId = CatalogItemId ?? CatalogItemIdSnake ?? ProductId ?? ProductIdSnake ?? 0,
                Quantity = Quantity ?? Units ?? 1
            });
        }

        return resolved;
    }

    public Address? ResolveAddress()
    {
        var address = ShippingAddress ?? ShippingAddressSnake ?? ShipToAddress ?? ShipToAddressSnake;
        return address?.ToAddress();
    }
}

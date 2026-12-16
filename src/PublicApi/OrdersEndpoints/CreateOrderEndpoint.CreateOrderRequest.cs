using System.Collections.Generic;
using System.Text.Json.Serialization;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.PublicApi.OrdersEndpoints;

public class CreateOrderRequest : BaseRequest
{
    public List<CreateOrderItemRequest>? Items { get; set; }
    public List<CreateOrderItemRequest>? OrderItems { get; set; }
    public ShippingAddressRequest? ShippingAddress { get; set; }

    public List<OrderItemInput> ToItemInputs()
    {
        var source = Items ?? OrderItems;
        var result = new List<OrderItemInput>();
        if (source is null)
        {
            return result;
        }
        foreach (var item in source)
        {
            if (item is null)
            {
                continue;
            }
            result.Add(new OrderItemInput
            {
                CatalogItemId = item.CatalogItemId ?? item.Id ?? 0,
                Quantity = item.Quantity ?? item.Units ?? 0
            });
        }
        return result;
    }
}

public class CreateOrderItemRequest
{
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int? CatalogItemId { get; set; }

    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int? Id { get; set; }

    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int? Quantity { get; set; }

    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int? Units { get; set; }
}

public class ShippingAddressRequest
{
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? CountryCode { get; set; }
    public string? ZipCode { get; set; }
    public string? PostalCode { get; set; }
}

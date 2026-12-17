using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    public string? ProductHandle { get; set; }
    public string? ProductPricePointHandle { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? AdditionalData { get; set; }

    public string? ResolveProductHandle()
    {
        return ResolveString(ProductHandle, "product_handle", "productHandle", "handle", "planHandle", "plan_handle");
    }

    public string? ResolveProductPricePointHandle()
    {
        return ResolveString(ProductPricePointHandle, "product_price_point_handle", "productPricePointHandle", "pricePointHandle", "price_point_handle");
    }

    private string? ResolveString(string? directValue, params string[] aliases)
    {
        if (!string.IsNullOrWhiteSpace(directValue))
        {
            return directValue.Trim();
        }

        if (AdditionalData is null)
        {
            return null;
        }

        foreach (var alias in aliases)
        {
            foreach (var entry in AdditionalData)
            {
                if (string.Equals(entry.Key, alias, StringComparison.OrdinalIgnoreCase)
                    && entry.Value.ValueKind == JsonValueKind.String)
                {
                    var value = entry.Value.GetString();
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        return value.Trim();
                    }
                }
            }
        }

        return null;
    }
}

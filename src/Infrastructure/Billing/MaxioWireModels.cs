using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// JSON serialization settings shared by the Maxio client.
/// </summary>
internal static class MaxioJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>
    /// Deserializes a single object from a Maxio response, tolerating both the wrapped
    /// shape ({"customer": {...}}) and the bare shape ({...}).
    /// </summary>
    public static T? ReadObject<T>(JsonElement element) where T : class
    {
        if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty("errors", out _))
        {
            // Error payloads are handled by the caller; never deserialize them into a model.
            return null;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        // If the object has exactly one property whose value is an object, unwrap it
        // (Maxio wraps single-resource responses in the resource name, e.g. {"subscription": {...}}).
        var properties = element.EnumerateObject().ToList();
        if (properties.Count == 1 && properties[0].Value.ValueKind == JsonValueKind.Object)
        {
            return properties[0].Value.Deserialize<T>(Options);
        }

        return element.Deserialize<T>(Options);
    }

    /// <summary>
    /// Deserializes a list from a Maxio response, tolerating wrapped items
    /// ([{"product": {...}}, ...]) and bare items ([{...}, ...]).
    /// </summary>
    public static IReadOnlyList<T> ReadList<T>(JsonElement element) where T : class
    {
        var results = new List<T>();
        if (element.ValueKind != JsonValueKind.Array)
        {
            return results;
        }

        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var properties = item.EnumerateObject().ToList();
            if (properties.Count == 1 && properties[0].Value.ValueKind == JsonValueKind.Object)
            {
                var unwrapped = properties[0].Value.Deserialize<T>(Options);
                if (unwrapped is not null)
                {
                    results.Add(unwrapped);
                }
            }
            else
            {
                var bare = item.Deserialize<T>(Options);
                if (bare is not null)
                {
                    results.Add(bare);
                }
            }
        }

        return results;
    }

    /// <summary>
    /// Extracts the error messages from a Maxio error response body. Maxio returns
    /// either {"errors": ["...", ...]} or {"errors": "..."} (both observed in the wild).
    /// </summary>
    public static IReadOnlyList<string> ReadErrors(string payload)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(payload))
        {
            return errors;
        }

        try
        {
            using var document = JsonDocument.Parse(payload);
            CollectErrors(document.RootElement, errors);
        }
        catch (JsonException)
        {
            // Non-JSON error body (e.g. gateway HTML); keep whatever status code we have.
            errors.Add(payload.Length > 500 ? payload[..500] : payload);
        }

        return errors;
    }

    private static void CollectErrors(JsonElement element, List<string> errors)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                CollectErrors(item, errors);
            }

            return;
        }

        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                CollectErrors(property.Value, errors);
            }

            return;
        }

        if (element.ValueKind == JsonValueKind.String)
        {
            var value = element.GetString();
            if (!string.IsNullOrWhiteSpace(value))
            {
                errors.Add(value!);
            }
        }
    }
}

internal sealed class MaxioCustomerRequest
{
    [JsonPropertyName("first_name")] public string? FirstName { get; set; }
    [JsonPropertyName("last_name")] public string? LastName { get; set; }
    [JsonPropertyName("email")] public string? Email { get; set; }
    [JsonPropertyName("organization")] public string? Organization { get; set; }
    [JsonPropertyName("reference")] public string? Reference { get; set; }
}

internal sealed class MaxioCreateCustomerBody
{
    [JsonPropertyName("customer")] public MaxioCustomerRequest? Customer { get; set; }
}

internal sealed class MaxioSubscriptionRequest
{
    [JsonPropertyName("product_handle")] public string? ProductHandle { get; set; }
    [JsonPropertyName("customer_reference")] public string? CustomerReference { get; set; }
    [JsonPropertyName("reference")] public string? Reference { get; set; }
    [JsonPropertyName("payment_collection_method")] public string? PaymentCollectionMethod { get; set; }
}

internal sealed class MaxioCreateSubscriptionBody
{
    [JsonPropertyName("subscription")] public MaxioSubscriptionRequest? Subscription { get; set; }
}

internal sealed class MaxioCustomer
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("reference")] public string? Reference { get; set; }
    [JsonPropertyName("email")] public string? Email { get; set; }
    [JsonPropertyName("first_name")] public string? FirstName { get; set; }
    [JsonPropertyName("last_name")] public string? LastName { get; set; }
    [JsonPropertyName("organization")] public string? Organization { get; set; }
}

internal sealed class MaxioProductFamily
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("handle")] public string? Handle { get; set; }
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("archived_at")] public DateTimeOffset? ArchivedAt { get; set; }
}

internal sealed class MaxioProduct
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("handle")] public string? Handle { get; set; }
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("description")] public string? Description { get; set; }
    [JsonPropertyName("price_in_cents")] public int PriceInCents { get; set; }
    [JsonPropertyName("interval")] public int Interval { get; set; }
    [JsonPropertyName("interval_unit")] public string? IntervalUnit { get; set; }
    [JsonPropertyName("archived_at")] public DateTimeOffset? ArchivedAt { get; set; }
    [JsonPropertyName("product_family")] public MaxioProductFamily? ProductFamily { get; set; }
}

internal sealed class MaxioSubscription
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("state")] public string? State { get; set; }
    [JsonPropertyName("reference")] public string? Reference { get; set; }
    [JsonPropertyName("product_price_in_cents")] public int? ProductPriceInCents { get; set; }
    [JsonPropertyName("current_period_started_at")] public DateTimeOffset? CurrentPeriodStartedAt { get; set; }
    [JsonPropertyName("current_period_ends_at")] public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    [JsonPropertyName("activated_at")] public DateTimeOffset? ActivatedAt { get; set; }
    [JsonPropertyName("created_at")] public DateTimeOffset? CreatedAt { get; set; }
    [JsonPropertyName("canceled_at")] public DateTimeOffset? CanceledAt { get; set; }
    [JsonPropertyName("cancel_at_end_of_period")] public bool? CancelAtEndOfPeriod { get; set; }
    [JsonPropertyName("payment_collection_method")] public string? PaymentCollectionMethod { get; set; }
    [JsonPropertyName("product")] public MaxioProduct? Product { get; set; }
    [JsonPropertyName("customer")] public MaxioCustomer? Customer { get; set; }
}
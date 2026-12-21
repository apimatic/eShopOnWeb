using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

// Wire models for the Maxio Advanced Billing API, modeled directly on the schemas in
// the authoritative OpenAPI specification (maxio-spec/maxio). Maxio uses snake_case
// JSON; every property below is annotated with its exact JSON name.

/// <summary>Corresponds to components/schemas/Product-Family.yaml in the Maxio spec.</summary>
public class MaxioProductFamily
{
    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("handle")]
    public string? Handle { get; set; }

    [JsonPropertyName("archived_at")]
    public DateTimeOffset? ArchivedAt { get; set; }
}

/// <summary>Wrapper for the single-object Product-Family-Response.yaml schema.</summary>
public class ProductFamilyEnvelope
{
    [JsonPropertyName("product_family")]
    public MaxioProductFamily? ProductFamily { get; set; }
}

/// <summary>Corresponds to components/schemas/Product.yaml in the Maxio spec.</summary>
public class MaxioProduct
{
    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("handle")]
    public string? Handle { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("price_in_cents")]
    public long PriceInCents { get; set; }

    [JsonPropertyName("interval")]
    public int Interval { get; set; }

    [JsonPropertyName("interval_unit")]
    public string? IntervalUnit { get; set; }

    [JsonPropertyName("taxable")]
    public bool Taxable { get; set; }

    [JsonPropertyName("archived_at")]
    public DateTimeOffset? ArchivedAt { get; set; }
}

/// <summary>Wrapper for the single-object Product-Response.yaml schema.</summary>
public class ProductEnvelope
{
    [JsonPropertyName("product")]
    public MaxioProduct? Product { get; set; }
}

/// <summary>Corresponds to components/schemas/Customer.yaml in the Maxio spec.</summary>
public class MaxioCustomer
{
    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("reference")]
    public string? Reference { get; set; }

    [JsonPropertyName("email")]
    public string? Email { get; set; }

    [JsonPropertyName("first_name")]
    public string? FirstName { get; set; }

    [JsonPropertyName("last_name")]
    public string? LastName { get; set; }
}

/// <summary>Wrapper for the single-object Customer-Response.yaml schema.</summary>
public class CustomerEnvelope
{
    [JsonPropertyName("customer")]
    public MaxioCustomer? Customer { get; set; }
}

/// <summary>Corresponds to components/schemas/Subscription.yaml in the Maxio spec.</summary>
public class MaxioSubscription
{
    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("state")]
    public string? State { get; set; }

    [JsonPropertyName("product_price_in_cents")]
    public long ProductPriceInCents { get; set; }

    [JsonPropertyName("current_period_started_at")]
    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }

    [JsonPropertyName("current_period_ends_at")]
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }

    [JsonPropertyName("next_assessment_at")]
    public DateTimeOffset? NextAssessmentAt { get; set; }

    [JsonPropertyName("activated_at")]
    public DateTimeOffset? ActivatedAt { get; set; }

    [JsonPropertyName("created_at")]
    public DateTimeOffset? CreatedAt { get; set; }

    [JsonPropertyName("canceled_at")]
    public DateTimeOffset? CanceledAt { get; set; }

    [JsonPropertyName("expires_at")]
    public DateTimeOffset? ExpiresAt { get; set; }

    /// <summary>Nested product (plan) details, returned on subscription responses.</summary>
    [JsonPropertyName("product")]
    public MaxioProduct? Product { get; set; }

    /// <summary>Nested customer details, returned on subscription responses.</summary>
    [JsonPropertyName("customer")]
    public MaxioCustomer? Customer { get; set; }
}

/// <summary>Wrapper for the single-object Subscription-Response.yaml schema.</summary>
public class SubscriptionEnvelope
{
    [JsonPropertyName("subscription")]
    public MaxioSubscription? Subscription { get; set; }
}

/// <summary>Request body for POST /customers.json (Create-Customer-Request.yaml).</summary>
public class CreateCustomerRequestBody
{
    [JsonPropertyName("customer")]
    public CreateCustomerBody Customer { get; set; } = new();
}

public class CreateCustomerBody
{
    [JsonPropertyName("first_name")]
    public string FirstName { get; set; } = string.Empty;

    [JsonPropertyName("last_name")]
    public string LastName { get; set; } = string.Empty;

    [JsonPropertyName("email")]
    public string Email { get; set; } = string.Empty;

    /// <summary>
    /// Unique identifier from the merchant application. Per the spec, only one
    /// customer may exist for a given reference value — this is what makes the
    /// eShopOnWeb -> Maxio customer mapping idempotent.
    /// </summary>
    [JsonPropertyName("reference")]
    public string Reference { get; set; } = string.Empty;
}

/// <summary>Request body for POST /subscriptions.json (Create-Subscription-Request.yaml).</summary>
public class CreateSubscriptionRequestBody
{
    [JsonPropertyName("subscription")]
    public CreateSubscriptionBody Subscription { get; set; } = new();
}

public class CreateSubscriptionBody
{
    [JsonPropertyName("product_handle")]
    public string? ProductHandle { get; set; }

    [JsonPropertyName("product_id")]
    public int? ProductId { get; set; }

    [JsonPropertyName("customer_id")]
    public int CustomerId { get; set; }

    /// <summary>
    /// How the subscription is collected: "automatic", "remittance" or "prepaid"
    /// (Collection-Method.yaml in the spec). "remittance" bills by invoice and does
    /// not require a payment method on file at signup.
    /// </summary>
    [JsonPropertyName("payment_collection_method")]
    public string? PaymentCollectionMethod { get; set; }

    /// <summary>Merchant-provided reference for the subscription itself (traceability).</summary>
    [JsonPropertyName("reference")]
    public string? Reference { get; set; }
}

/// <summary>
/// Parses Maxio error responses (see components/schemas/errors/* in the spec). The
/// "errors" property may be an array of strings, a map of field -> message(s), or a
/// plain string; anything unparseable is surfaced as the raw body.
/// </summary>
internal static class MaxioErrorParser
{
    public static IReadOnlyList<string> ExtractErrors(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return Array.Empty<string>();
        }

        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object &&
                document.RootElement.TryGetProperty("errors", out var errors))
            {
                switch (errors.ValueKind)
                {
                    case System.Text.Json.JsonValueKind.Array:
                        var list = new List<string>();
                        foreach (var item in errors.EnumerateArray())
                        {
                            list.Add(item.ValueKind == System.Text.Json.JsonValueKind.String
                                ? item.GetString() ?? string.Empty
                                : item.ToString());
                        }
                        return list;

                    case System.Text.Json.JsonValueKind.Object:
                        var map = new List<string>();
                        foreach (var property in errors.EnumerateObject())
                        {
                            map.Add(property.Value.ValueKind == System.Text.Json.JsonValueKind.Array
                                ? $"{property.Name}: {string.Join("; ", property.Value.EnumerateArray())}"
                                : $"{property.Name}: {property.Value}");
                        }
                        return map;

                    case System.Text.Json.JsonValueKind.String:
                        return new[] { errors.GetString() ?? string.Empty };
                }
            }
        }
        catch (System.Text.Json.JsonException)
        {
            // Not JSON (or not parseable) — fall through and surface the raw body.
        }

        return new[] { body };
    }
}
using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.Maxio.Models;

/// <summary>
/// JSON options shared by the Maxio client. The Maxio API speaks snake_case JSON
/// (per the OpenAPI specification examples), so responses are read case-insensitively
/// and requests are written with a snake_case naming policy.
/// </summary>
public static class MaxioJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}

/// <summary>
/// Maxio customer (spec: components/schemas/Customer.yaml). Only the fields the
/// eShopOnWeb subscription flow consumes are modeled.
/// </summary>
public sealed class MaxioCustomer
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("first_name")]
    public string? FirstName { get; set; }

    [JsonPropertyName("last_name")]
    public string? LastName { get; set; }

    [JsonPropertyName("email")]
    public string? Email { get; set; }

    [JsonPropertyName("organization")]
    public string? Organization { get; set; }

    /// <summary>App-provided unique identifier for the customer (eShopOnWeb user reference).</summary>
    [JsonPropertyName("reference")]
    public string? Reference { get; set; }

    [JsonPropertyName("created_at")]
    public DateTimeOffset? CreatedAt { get; set; }

    [JsonPropertyName("updated_at")]
    public DateTimeOffset? UpdatedAt { get; set; }
}

/// <summary>Envelope for endpoints that return a single customer (spec: Customer-Response.yaml).</summary>
public sealed class CustomerEnvelope
{
    [JsonPropertyName("customer")]
    public MaxioCustomer? Customer { get; set; }
}

/// <summary>Maxio product family (spec: components/schemas/Product-Family.yaml).</summary>
public sealed class MaxioProductFamily
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("handle")]
    public string? Handle { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("archived_at")]
    public DateTimeOffset? ArchivedAt { get; set; }
}

/// <summary>Maxio product (spec: components/schemas/Product.yaml). Plans are products within a product family.</summary>
public sealed class MaxioProduct
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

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

    [JsonPropertyName("require_credit_card")]
    public bool RequireCreditCard { get; set; }

    [JsonPropertyName("taxable")]
    public bool Taxable { get; set; }

    [JsonPropertyName("trial_price_in_cents")]
    public long? TrialPriceInCents { get; set; }

    [JsonPropertyName("initial_charge_in_cents")]
    public long? InitialChargeInCents { get; set; }

    [JsonPropertyName("archived_at")]
    public DateTimeOffset? ArchivedAt { get; set; }

    [JsonPropertyName("product_family")]
    public MaxioProductFamily? ProductFamily { get; set; }

    [JsonPropertyName("product_price_point_id")]
    public long? ProductPricePointId { get; set; }
}

/// <summary>Envelope for endpoints that return a single product (spec: Product-Response.yaml).</summary>
public sealed class ProductEnvelope
{
    [JsonPropertyName("product")]
    public MaxioProduct? Product { get; set; }
}

/// <summary>
/// Maxio subscription (spec: components/schemas/Subscription.yaml). Only the fields the
/// eShopOnWeb subscription flow consumes are modeled.
/// </summary>
public sealed class MaxioSubscription
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    /// <summary>Subscription state, e.g. active / trialing / past_due / canceled (spec: Subscription-State.yaml).</summary>
    [JsonPropertyName("state")]
    public string? State { get; set; }

    /// <summary>App-provided reference for the subscription.</summary>
    [JsonPropertyName("reference")]
    public string? Reference { get; set; }

    [JsonPropertyName("balance_in_cents")]
    public long BalanceInCents { get; set; }

    [JsonPropertyName("product_price_in_cents")]
    public long? ProductPriceInCents { get; set; }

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

    [JsonPropertyName("updated_at")]
    public DateTimeOffset? UpdatedAt { get; set; }

    [JsonPropertyName("canceled_at")]
    public DateTimeOffset? CanceledAt { get; set; }

    [JsonPropertyName("expires_at")]
    public DateTimeOffset? ExpiresAt { get; set; }

    [JsonPropertyName("cancel_at_end_of_period")]
    public bool? CancelAtEndOfPeriod { get; set; }

    [JsonPropertyName("payment_collection_method")]
    public string? PaymentCollectionMethod { get; set; }

    [JsonPropertyName("customer")]
    public MaxioCustomer? Customer { get; set; }

    [JsonPropertyName("product")]
    public MaxioProduct? Product { get; set; }
}

/// <summary>Envelope for endpoints that return a single subscription (spec: Subscription-Response.yaml).</summary>
public sealed class SubscriptionEnvelope
{
    [JsonPropertyName("subscription")]
    public MaxioSubscription? Subscription { get; set; }
}

/// <summary>
/// Error body shared by Maxio endpoints (spec: components/schemas/errors/Error-List-Response.yaml
/// and friends). The "errors" value may be a list of strings, a map of field to messages,
/// or a bare string depending on the endpoint.
/// </summary>
public sealed class MaxioErrorEnvelope
{
    [JsonPropertyName("errors")]
    public JsonElement? Errors { get; set; }

    /// <summary>Flattens whatever shape "errors" has into a list of messages.</summary>
    public IReadOnlyList<string> FlattenErrors()
    {
        var messages = new List<string>();
        if (Errors is not { } errors)
        {
            return messages;
        }

        switch (errors.ValueKind)
        {
            case JsonValueKind.String:
                messages.Add(errors.GetString() ?? string.Empty);
                break;
            case JsonValueKind.Array:
                foreach (var item in errors.EnumerateArray())
                {
                    AppendValues(item, messages);
                }
                break;
            case JsonValueKind.Object:
                foreach (var property in errors.EnumerateObject())
                {
                    AppendValues(property.Value, messages);
                }
                break;
            default:
                messages.Add(errors.ToString());
                break;
        }

        return messages;
    }

    private static void AppendValues(JsonElement element, List<string> messages)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                messages.Add(element.GetString() ?? string.Empty);
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    AppendValues(item, messages);
                }
                break;
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    AppendValues(property.Value, messages);
                }
                break;
            default:
                messages.Add(element.ToString());
                break;
        }
    }
}

/// <summary>
/// Request wrapper for POST /customers.json (spec: Create-Customer-Request.yaml —
/// the customer payload is nested under a required "customer" key).
/// </summary>
public sealed class CreateMaxioCustomerEnvelope
{
    [JsonPropertyName("customer")]
    public CreateMaxioCustomerRequest Customer { get; set; } = new();
}

/// <summary>Payload for POST /customers.json (spec: Create-Customer.yaml).</summary>
public sealed class CreateMaxioCustomerRequest
{
    [JsonPropertyName("first_name")]
    public string FirstName { get; set; } = string.Empty;

    [JsonPropertyName("last_name")]
    public string LastName { get; set; } = string.Empty;

    [JsonPropertyName("email")]
    public string Email { get; set; } = string.Empty;

    [JsonPropertyName("reference")]
    public string? Reference { get; set; }

    [JsonPropertyName("organization")]
    public string? Organization { get; set; }
}

/// <summary>
/// Request wrapper for POST /subscriptions.json (spec: Create-Subscription-Request.yaml —
/// the subscription payload is nested under a required "subscription" key).
/// </summary>
public sealed class CreateMaxioSubscriptionEnvelope
{
    [JsonPropertyName("subscription")]
    public CreateMaxioSubscriptionRequest Subscription { get; set; } = new();
}

/// <summary>
/// Payload for POST /subscriptions.json (spec: Create-Subscription.yaml).
/// A subscription is identified by product_handle plus an existing customer
/// (customer_id or customer_reference).
/// </summary>
public sealed class CreateMaxioSubscriptionRequest
{
    [JsonPropertyName("product_handle")]
    public string? ProductHandle { get; set; }

    [JsonPropertyName("customer_id")]
    public long? CustomerId { get; set; }

    [JsonPropertyName("customer_reference")]
    public string? CustomerReference { get; set; }

    [JsonPropertyName("reference")]
    public string? Reference { get; set; }

    [JsonPropertyName("receives_invoice_emails")]
    public string? ReceivesInvoiceEmails { get; set; }

    [JsonPropertyName("payment_collection_method")]
    public string? PaymentCollectionMethod { get; set; }

    /// <summary>
    /// Optional future billing date. When set, no trial or initial charge is applied at
    /// creation time (spec: Create-Subscription.yaml, next_billing_at).
    /// </summary>
    [JsonPropertyName("next_billing_at")]
    public DateTimeOffset? NextBillingAt { get; set; }
}
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class MaxioProductItem
{
    [JsonPropertyName("product")]
    public MaxioProduct Product { get; set; } = new();
}

internal sealed class MaxioProduct
{
    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("handle")]
    public string? Handle { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("price_in_cents")]
    public long PriceInCents { get; set; }

    [JsonPropertyName("interval")]
    public int Interval { get; set; }

    [JsonPropertyName("interval_unit")]
    public string IntervalUnit { get; set; } = string.Empty;

    [JsonPropertyName("require_credit_card")]
    public bool RequireCreditCard { get; set; }

    [JsonPropertyName("archived_at")]
    public string? ArchivedAt { get; set; }

    [JsonPropertyName("product_family")]
    public MaxioProductFamily? ProductFamily { get; set; }
}

internal sealed class MaxioProductFamily
{
    [JsonPropertyName("handle")]
    public string? Handle { get; set; }
}

internal sealed class MaxioSiteResponse
{
    [JsonPropertyName("site")]
    public MaxioSite Site { get; set; } = new();
}

internal sealed class MaxioSite
{
    [JsonPropertyName("currency")]
    public string Currency { get; set; } = string.Empty;

    [JsonPropertyName("test")]
    public bool Test { get; set; }

    [JsonPropertyName("relationship_invoicing_enabled")]
    public bool RelationshipInvoicingEnabled { get; set; }
}

internal sealed class MaxioCustomerResponse
{
    [JsonPropertyName("customer")]
    public MaxioCustomer Customer { get; set; } = new();
}

internal sealed class MaxioCustomer
{
    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("reference")]
    public string? Reference { get; set; }
}

internal sealed class MaxioCustomerCreateRequest
{
    [JsonPropertyName("customer")]
    public MaxioCustomerAttributes Customer { get; set; } = new();
}

internal sealed class MaxioCustomerAttributes
{
    [JsonPropertyName("first_name")]
    public string FirstName { get; set; } = string.Empty;

    [JsonPropertyName("last_name")]
    public string LastName { get; set; } = string.Empty;

    [JsonPropertyName("email")]
    public string Email { get; set; } = string.Empty;

    [JsonPropertyName("reference")]
    public string Reference { get; set; } = string.Empty;
}

internal sealed class MaxioSubscriptionItem
{
    [JsonPropertyName("subscription")]
    public MaxioSubscription Subscription { get; set; } = new();
}

internal sealed class MaxioSubscriptionResponse
{
    [JsonPropertyName("subscription")]
    public MaxioSubscription Subscription { get; set; } = new();
}

internal sealed class MaxioSubscription
{
    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("reference")]
    public string? Reference { get; set; }

    [JsonPropertyName("state")]
    public string State { get; set; } = string.Empty;

    [JsonPropertyName("product_price_in_cents")]
    public long? ProductPriceInCents { get; set; }

    [JsonPropertyName("current_period_ends_at")]
    public System.DateTimeOffset? CurrentPeriodEndsAt { get; set; }

    [JsonPropertyName("next_assessment_at")]
    public System.DateTimeOffset? NextAssessmentAt { get; set; }

    [JsonPropertyName("customer")]
    public MaxioCustomer? Customer { get; set; }

    [JsonPropertyName("product")]
    public MaxioProduct? Product { get; set; }
}

internal sealed class MaxioSubscriptionCreateRequest
{
    [JsonPropertyName("subscription")]
    public MaxioSubscriptionAttributes Subscription { get; set; } = new();

    [JsonPropertyName("uniqueness_token")]
    public string UniquenessToken { get; set; } = string.Empty;
}

internal sealed class MaxioSubscriptionAttributes
{
    [JsonPropertyName("product_handle")]
    public string ProductHandle { get; set; } = string.Empty;

    [JsonPropertyName("customer_id")]
    public int CustomerId { get; set; }

    [JsonPropertyName("reference")]
    public string Reference { get; set; } = string.Empty;

    [JsonPropertyName("payment_collection_method")]
    public string PaymentCollectionMethod { get; set; } = string.Empty;
}

public sealed record SubscriptionPlanResponse(
    string PlanHandle,
    string Name,
    string? Description,
    decimal Price,
    long PriceInCents,
    string Currency,
    string BillingInterval);

public sealed record MySubscriptionResponse(
    int Id,
    string PlanHandle,
    string PlanName,
    decimal Price,
    long PriceInCents,
    string Currency,
    string State,
    System.DateTimeOffset? NextBillingDate,
    System.DateTimeOffset? NextAssessmentAt);

public sealed record SubscribeRequest(string PlanHandle);

public sealed record SubscribeResult(MySubscriptionResponse Subscription, bool Created);

public sealed record MySubscriptionsResponse(IReadOnlyList<MySubscriptionResponse> Subscriptions);

internal sealed record MaxioCatalog(
    IReadOnlyList<MaxioProduct> Products,
    string Currency,
    string PaymentCollectionMethod);

internal sealed record MaxioSubscribeResponse(MySubscriptionResponse Subscription);

public sealed class MaxioConfigurationException : System.Exception
{
    public MaxioConfigurationException(string message) : base(message) { }
}

public sealed class MaxioApiException : System.Exception
{
    public MaxioApiException(System.Net.HttpStatusCode statusCode, string? errorDetails = null)
        : base(string.IsNullOrWhiteSpace(errorDetails)
            ? $"Maxio returned HTTP {(int)statusCode} ({statusCode})."
            : $"Maxio returned HTTP {(int)statusCode} ({statusCode}): {errorDetails}")
    {
        StatusCode = statusCode;
    }

    public System.Net.HttpStatusCode StatusCode { get; }
}

public sealed class SubscriptionPlanNotFoundException : System.Exception
{
    public SubscriptionPlanNotFoundException(string planHandle)
        : base($"Subscription plan '{planHandle}' is not available.") { }
}

public sealed class ExistingSubscriptionMismatchException : System.Exception
{
    public ExistingSubscriptionMismatchException()
        : base("The existing Maxio subscription does not match this signup request.") { }
}

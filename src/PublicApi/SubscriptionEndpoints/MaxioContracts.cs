using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class MaxioProductEnvelope
{
    [JsonPropertyName("product")]
    public MaxioProduct? Product { get; set; }
}

internal sealed class MaxioProduct
{
    [JsonPropertyName("id")]
    public long? Id { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("handle")]
    public string? Handle { get; set; }

    [JsonPropertyName("price_in_cents")]
    public long? PriceInCents { get; set; }

    [JsonPropertyName("interval")]
    public int? Interval { get; set; }

    [JsonPropertyName("interval_unit")]
    public string? IntervalUnit { get; set; }

    [JsonPropertyName("archived_at")]
    public DateTimeOffset? ArchivedAt { get; set; }
}

internal sealed class MaxioCustomerEnvelope
{
    [JsonPropertyName("customer")]
    public MaxioCustomer? Customer { get; set; }
}

internal sealed class MaxioCustomer
{
    [JsonPropertyName("id")]
    public long? Id { get; set; }

    [JsonPropertyName("reference")]
    public string? Reference { get; set; }
}

internal sealed class MaxioCreateCustomerRequest
{
    [JsonPropertyName("customer")]
    public required MaxioCreateCustomer Customer { get; set; }
}

internal sealed class MaxioCreateCustomer
{
    [JsonPropertyName("first_name")]
    public required string FirstName { get; set; }

    [JsonPropertyName("last_name")]
    public required string LastName { get; set; }

    [JsonPropertyName("email")]
    public required string Email { get; set; }

    [JsonPropertyName("reference")]
    public required string Reference { get; set; }
}

internal sealed class MaxioCreateSubscriptionRequest
{
    [JsonPropertyName("subscription")]
    public required MaxioCreateSubscription Subscription { get; set; }
}

internal sealed class MaxioCreateSubscription
{
    [JsonPropertyName("product_handle")]
    public required string ProductHandle { get; set; }

    [JsonPropertyName("customer_id")]
    public required long CustomerId { get; set; }

    [JsonPropertyName("reference")]
    public required string Reference { get; set; }

    [JsonPropertyName("payment_collection_method")]
    public required string PaymentCollectionMethod { get; set; }
}

internal sealed class MaxioSiteEnvelope
{
    [JsonPropertyName("site")]
    public MaxioSite? Site { get; set; }
}

internal sealed class MaxioSite
{
    [JsonPropertyName("currency")]
    public string? Currency { get; set; }

    [JsonPropertyName("relationship_invoicing_enabled")]
    public bool RelationshipInvoicingEnabled { get; set; }
}

internal sealed class MaxioSubscriptionEnvelope
{
    [JsonPropertyName("subscription")]
    public MaxioSubscription? Subscription { get; set; }
}

internal sealed class MaxioErrorListResponse
{
    [JsonPropertyName("errors")]
    public List<string>? Errors { get; set; }
}

internal sealed class MaxioSubscription
{
    [JsonPropertyName("id")]
    public long? Id { get; set; }

    [JsonPropertyName("state")]
    public string? State { get; set; }

    [JsonPropertyName("reference")]
    public string? Reference { get; set; }

    [JsonPropertyName("product_price_in_cents")]
    public long? ProductPriceInCents { get; set; }

    [JsonPropertyName("currency")]
    public string? Currency { get; set; }

    [JsonPropertyName("current_period_ends_at")]
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }

    [JsonPropertyName("next_assessment_at")]
    public DateTimeOffset? NextAssessmentAt { get; set; }

    [JsonPropertyName("customer")]
    public MaxioSubscriptionCustomer? Customer { get; set; }

    [JsonPropertyName("product")]
    public MaxioSubscriptionProduct? Product { get; set; }
}

internal sealed class MaxioSubscriptionCustomer
{
    [JsonPropertyName("id")]
    public long? Id { get; set; }
}

internal sealed class MaxioSubscriptionProduct
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("handle")]
    public string? Handle { get; set; }

    [JsonPropertyName("price_in_cents")]
    public long? PriceInCents { get; set; }

    [JsonPropertyName("interval")]
    public int? Interval { get; set; }

    [JsonPropertyName("interval_unit")]
    public string? IntervalUnit { get; set; }
}

internal sealed class MaxioApiError : Exception
{
    public MaxioApiError(int statusCode, IReadOnlyList<string>? errors = null) : base($"Maxio returned HTTP {statusCode}.")
    {
        StatusCode = statusCode;
        Errors = errors ?? Array.Empty<string>();
    }

    public int StatusCode { get; }
    public IReadOnlyList<string> Errors { get; }
}

public sealed class SubscriptionPlanDto
{
    public required string ProductHandle { get; init; }
    public required string Name { get; init; }
    public required long PriceInCents { get; init; }
    public decimal Price => PriceInCents / 100m;
    public string? Currency { get; init; }
    public int? BillingInterval { get; init; }
    public string? BillingIntervalUnit { get; init; }
}

public sealed class MySubscriptionDto
{
    public required long SubscriptionId { get; init; }
    public required string ProductHandle { get; init; }
    public required string PlanName { get; init; }
    public required string State { get; init; }
    public required long PriceInCents { get; init; }
    public decimal Price => PriceInCents / 100m;
    public string? Currency { get; init; }
    public string? BillingIntervalUnit { get; init; }
    public int? BillingInterval { get; init; }
    public DateTimeOffset? NextBillingDate { get; init; }
}

public sealed class SubscribeToPlanRequest
{
    public string ProductHandle { get; init; } = string.Empty;
}

public sealed class SubscribeResponse
{
    public required bool Created { get; init; }
    public required MySubscriptionDto Subscription { get; init; }
}

internal static class MaxioContractProjection
{
    public static MySubscriptionDto ToDto(MaxioSubscription subscription, string? fallbackCurrency = null)
    {
        var id = subscription.Id ?? throw new InvalidOperationException("Maxio subscription response did not include an ID.");
        var price = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0;

        return new MySubscriptionDto
        {
            SubscriptionId = id,
            ProductHandle = subscription.Product?.Handle ?? string.Empty,
            PlanName = subscription.Product?.Name ?? "Subscription plan",
            State = subscription.State ?? "unknown",
            PriceInCents = price,
            Currency = subscription.Currency ?? fallbackCurrency,
            BillingInterval = subscription.Product?.Interval,
            BillingIntervalUnit = subscription.Product?.IntervalUnit,
            NextBillingDate = subscription.CurrentPeriodEndsAt ?? subscription.NextAssessmentAt
        };
    }
}

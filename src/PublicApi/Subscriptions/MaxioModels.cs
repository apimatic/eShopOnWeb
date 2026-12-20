using System;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

// Wire models for the Maxio Billing API. Maxio uses snake_case JSON and wraps
// single resources in a root key (product, customer, subscription).

public sealed class MaxioProduct
{
    public long Id { get; set; }
    public string? Name { get; set; }
    public string? Handle { get; set; }
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public int Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public bool RequireCreditCard { get; set; }
    public DateTimeOffset? ArchivedAt { get; set; }
}

public sealed class MaxioProductEnvelope
{
    public MaxioProduct? Product { get; set; }
}

public sealed class MaxioCustomer
{
    public long Id { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? Email { get; set; }
    public string? Reference { get; set; }
}

public sealed class MaxioCustomerEnvelope
{
    public MaxioCustomer? Customer { get; set; }
}

public sealed class MaxioSubscription
{
    public long Id { get; set; }
    public string? State { get; set; }
    public long ProductPriceInCents { get; set; }
    public long? CustomerId { get; set; }
    public string? Reference { get; set; }
    public bool CancelAtEndOfPeriod { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? NextAssessmentAt { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
    public MaxioCustomer? Customer { get; set; }
    public MaxioProduct? Product { get; set; }
}

public sealed class MaxioSubscriptionEnvelope
{
    public MaxioSubscription? Subscription { get; set; }
}

public sealed class MaxioSite
{
    public bool RelationshipInvoicingEnabled { get; set; }
}

public sealed class MaxioSiteEnvelope
{
    public MaxioSite? Site { get; set; }
}

public sealed class CreateCustomerPayload
{
    public required string FirstName { get; init; }
    public required string LastName { get; init; }
    public required string Email { get; init; }
    public required string Reference { get; init; }
}

public sealed class CreateSubscriptionPayload
{
    public long ProductId { get; init; }
    public long CustomerId { get; init; }
    public required string Reference { get; init; }

    // Chosen from the site's documented invoicing capability; no card capture is attempted.
    [JsonPropertyName("payment_collection_method")]
    public string PaymentCollectionMethod { get; init; } = "invoice";
}

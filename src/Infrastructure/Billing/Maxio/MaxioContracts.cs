using System;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

// Wire formats of the Maxio Advanced Billing API, limited to the fields this application uses.
// Serialized with a snake_case naming policy.

internal record MaxioProductEnvelope(MaxioProduct Product);

internal record MaxioProduct
{
    public string? Handle { get; init; }
    public string? Name { get; init; }
    public string? Description { get; init; }
    public long PriceInCents { get; init; }
    public int Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public long? InitialChargeInCents { get; init; }
    public int? TrialInterval { get; init; }
    public string? TrialIntervalUnit { get; init; }
    public bool? RequireCreditCard { get; init; }
    public DateTimeOffset? ArchivedAt { get; init; }
}

internal record MaxioCustomerEnvelope(MaxioCustomer Customer);

internal record MaxioCustomer
{
    public long Id { get; init; }
    public string? Reference { get; init; }
}

internal record MaxioSubscriptionEnvelope(MaxioSubscription Subscription);

internal record MaxioSubscription
{
    public long Id { get; init; }
    public string? State { get; init; }
    public long? ProductPriceInCents { get; init; }
    public string? Currency { get; init; }
    public DateTimeOffset? NextAssessmentAt { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? CanceledAt { get; init; }
    public bool? CancelAtEndOfPeriod { get; init; }
    public string? PaymentCollectionMethod { get; init; }
    public MaxioProduct? Product { get; init; }
}

internal record MaxioSiteEnvelope(MaxioSite Site);

internal record MaxioSite
{
    public bool? RelationshipInvoicingEnabled { get; init; }
}

internal record MaxioCreateCustomerRequest(MaxioNewCustomer Customer);

internal record MaxioNewCustomer(string FirstName, string LastName, string Email, string Reference);

internal record MaxioCreateSubscriptionRequest(
    MaxioNewSubscription Subscription,
    [property: JsonPropertyName("uniqueness_token")] string UniquenessToken);

internal record MaxioNewSubscription(string ProductHandle, long CustomerId, string PaymentCollectionMethod);

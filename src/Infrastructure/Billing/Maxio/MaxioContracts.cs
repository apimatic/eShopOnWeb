using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

// The subset of Maxio's JSON this integration uses; property names map to snake_case.
// Reference: https://developers.maxio.com/http/advanced-billing-api/overview

internal record MaxioSiteEnvelope(MaxioSite? Site);

internal record MaxioSite
{
    public string? Currency { get; init; }
    public bool? RelationshipInvoicingEnabled { get; init; }
}

internal record MaxioProductEnvelope(MaxioProduct? Product);

internal record MaxioProduct
{
    public string? Handle { get; init; }
    public string? Name { get; init; }
    public string? Description { get; init; }
    public long? PriceInCents { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public long? InitialChargeInCents { get; init; }
    public long? TrialPriceInCents { get; init; }
    public int? TrialInterval { get; init; }
    public string? TrialIntervalUnit { get; init; }
    public bool? RequireCreditCard { get; init; }
    public DateTimeOffset? ArchivedAt { get; init; }
}

internal record MaxioCustomerEnvelope(MaxioCustomer? Customer);

internal record MaxioCustomer
{
    public long Id { get; init; }
}

internal record MaxioSubscriptionEnvelope(MaxioSubscription? Subscription);

internal record MaxioSubscription
{
    public long Id { get; init; }
    public string? State { get; init; }
    public string? Reference { get; init; }
    public long? ProductPriceInCents { get; init; }
    public string? Currency { get; init; }
    public DateTimeOffset? NextAssessmentAt { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public bool? CancelAtEndOfPeriod { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public MaxioProduct? Product { get; init; }
}

internal record CreateCustomerRequest(CreateCustomer Customer);

internal record CreateCustomer(string FirstName, string LastName, string Email, string Reference);

internal record CreateSubscriptionRequest(CreateSubscription Subscription);

internal record CreateSubscription(string ProductHandle, long CustomerId, string Reference, string PaymentCollectionMethod);

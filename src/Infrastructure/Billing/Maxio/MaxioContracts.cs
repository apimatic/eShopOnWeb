using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

// The parts of the Maxio Advanced Billing JSON this application uses. Property names are mapped to snake_case.
// Contract: https://developers.maxio.com/http/advanced-billing-api

internal record SiteResponse(MaxioSite Site);

internal record MaxioSite(string Currency, bool RelationshipInvoicingEnabled);

internal record ProductResponse(MaxioProduct Product);

internal record MaxioProduct
{
    public string? Handle { get; init; }
    public string? Name { get; init; }
    public string? Description { get; init; }
    public long PriceInCents { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public long? InitialChargeInCents { get; init; }
    public long? TrialPriceInCents { get; init; }
    public int? TrialInterval { get; init; }
    public string? TrialIntervalUnit { get; init; }
    public DateTimeOffset? ArchivedAt { get; init; }
    public bool? RequireCreditCard { get; init; }
}

internal record CustomerResponse(MaxioCustomer Customer);

internal record MaxioCustomer(long Id, string? Reference);

internal record CreateCustomerRequest(CreateCustomer Customer);

internal record CreateCustomer(string FirstName, string LastName, string Email, string Reference);

internal record SubscriptionResponse(MaxioSubscription Subscription);

internal record MaxioSubscription
{
    public long Id { get; init; }
    public string State { get; init; } = string.Empty;
    public string? Reference { get; init; }
    public string? Currency { get; init; }
    public long? ProductPriceInCents { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public DateTimeOffset? NextAssessmentAt { get; init; }
    public DateTimeOffset? CanceledAt { get; init; }
    public bool? CancelAtEndOfPeriod { get; init; }

    /// <summary>Null for subscriptions that were built from components only.</summary>
    public MaxioProduct? Product { get; init; }
}

internal record CreateSubscriptionRequest(CreateSubscription Subscription);

internal record CreateSubscription(string ProductHandle, long CustomerId, string Reference, string PaymentCollectionMethod);

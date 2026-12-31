using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

// The parts of the Maxio Advanced Billing JSON we use. Property names map to snake_case.
// https://developers.maxio.com/http/advanced-billing-api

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
    public int? TrialInterval { get; init; }
    public string? TrialIntervalUnit { get; init; }
    public bool? RequireCreditCard { get; init; }
    public DateTimeOffset? ArchivedAt { get; init; }
}

internal record MaxioSiteEnvelope(MaxioSite? Site);

internal record MaxioSite(string? Currency);

internal record MaxioCustomerEnvelope(MaxioCustomer? Customer);

internal record MaxioCustomer(long Id);

internal record MaxioCreateCustomerRequest(MaxioCreateCustomer Customer);

internal record MaxioCreateCustomer(string FirstName, string LastName, string Email, string Reference);

internal record MaxioSubscriptionEnvelope(MaxioSubscription? Subscription);

internal record MaxioSubscription
{
    public long Id { get; init; }
    public string? State { get; init; }
    public string? Reference { get; init; }
    public string? Currency { get; init; }
    public long? ProductPriceInCents { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public DateTimeOffset? NextAssessmentAt { get; init; }
    public bool? CancelAtEndOfPeriod { get; init; }
    public MaxioProduct? Product { get; init; }
}

internal record MaxioCreateSubscriptionRequest(MaxioCreateSubscription Subscription);

internal record MaxioCreateSubscription(long CustomerId, string ProductHandle, string Reference, string PaymentCollectionMethod);

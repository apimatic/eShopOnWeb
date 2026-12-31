using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

// The parts of the Maxio Advanced Billing payloads this integration uses. Property names map to snake_case.

internal record MaxioSiteResponse(MaxioSite? Site);
internal record MaxioSite(string? Currency);

internal record MaxioProductResponse(MaxioProduct? Product);
internal record MaxioProduct
{
    public string? Handle { get; init; }
    public string? Name { get; init; }
    public string? Description { get; init; }
    public long PriceInCents { get; init; }
    public int Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public long? InitialChargeInCents { get; init; }
    public long? TrialPriceInCents { get; init; }
    public int? TrialInterval { get; init; }
    public string? TrialIntervalUnit { get; init; }
    public bool? RequireCreditCard { get; init; }
    public DateTimeOffset? ArchivedAt { get; init; }
}

internal record MaxioCustomerResponse(MaxioCustomer? Customer);
internal record MaxioCustomer(long Id, string? Reference);

internal record MaxioSubscriptionResponse(MaxioSubscription? Subscription);
internal record MaxioSubscription
{
    public long Id { get; init; }
    public string? State { get; init; }
    public string? Reference { get; init; }
    public long? ProductPriceInCents { get; init; }
    public string? Currency { get; init; }
    public bool? CancelAtEndOfPeriod { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public DateTimeOffset? NextAssessmentAt { get; init; }
    public MaxioProduct? Product { get; init; }
}

internal record MaxioCreateCustomerRequest(MaxioNewCustomer Customer, string UniquenessToken);
internal record MaxioNewCustomer(string FirstName, string LastName, string Email, string Reference);

internal record MaxioCreateSubscriptionRequest(MaxioNewSubscription Subscription, string UniquenessToken);
internal record MaxioNewSubscription(string ProductHandle, long CustomerId, string Reference, string PaymentCollectionMethod);

using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

// The subset of the Maxio Advanced Billing resources this application uses. Property names map to snake_case JSON.

internal record MaxioSiteResponse(MaxioSite? Site);
internal record MaxioSite(string? Currency, bool? RelationshipInvoicingEnabled);

internal record MaxioProductResponse(MaxioProduct? Product);
internal record MaxioProductFamily(string? Handle);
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
    public DateTimeOffset? ArchivedAt { get; init; }
    public bool? RequireCreditCard { get; init; }
    public MaxioProductFamily? ProductFamily { get; init; }
}

internal record MaxioCustomerResponse(MaxioCustomer? Customer);
internal record MaxioCustomer(long Id);
internal record MaxioCreateCustomerRequest(MaxioCreateCustomer Customer);
internal record MaxioCreateCustomer(string FirstName, string LastName, string Email, string Reference);

internal record MaxioSubscriptionResponse(MaxioSubscription? Subscription);
internal record MaxioSubscription
{
    public long Id { get; init; }
    public string? State { get; init; }
    public string? Reference { get; init; }
    public long? ProductPriceInCents { get; init; }
    public string? Currency { get; init; }
    public DateTimeOffset? NextAssessmentAt { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public bool? CancelAtEndOfPeriod { get; init; }
    public MaxioProduct? Product { get; init; }
}
internal record MaxioCreateSubscriptionRequest(MaxioCreateSubscription Subscription);
internal record MaxioCreateSubscription(long CustomerId, string ProductHandle, string Reference, string PaymentCollectionMethod);

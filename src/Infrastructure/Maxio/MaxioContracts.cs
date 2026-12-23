using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// The subset of the schemas in Maxio's OpenAPI specification that this app uses. Property names map to the
// specification's snake_case names through MaxioBillingGateway's serializer options.

internal record SiteResponse(Site? Site);

internal record Site(string? Currency);

internal record ProductResponse(Product? Product);

internal record Product
{
    public string? Name { get; init; }
    public string? Handle { get; init; }
    public string? Description { get; init; }
    public long PriceInCents { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public long? InitialChargeInCents { get; init; }
    public long? TrialPriceInCents { get; init; }
    public int? TrialInterval { get; init; }
    public string? TrialIntervalUnit { get; init; }
    public bool RequireCreditCard { get; init; }
    public DateTimeOffset? ArchivedAt { get; init; }
}

internal record CustomerResponse(Customer? Customer);

internal record Customer(long Id);

internal record CreateCustomerRequest(CreateCustomer Customer);

internal record CreateCustomer(string FirstName, string LastName, string Email, string Reference);

internal record SubscriptionResponse(MaxioSubscription? Subscription);

internal record MaxioSubscription
{
    public long Id { get; init; }
    public string? State { get; init; }
    public string? Reference { get; init; }
    public long? ProductPriceInCents { get; init; }
    public string? Currency { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public DateTimeOffset? NextAssessmentAt { get; init; }
    public bool? CancelAtEndOfPeriod { get; init; }

    /// <summary>Null for subscriptions built from components only.</summary>
    public Product? Product { get; init; }
}

internal record CreateSubscriptionRequest(CreateSubscription Subscription);

internal record CreateSubscription(string ProductHandle, long CustomerId, string Reference, string PaymentCollectionMethod);

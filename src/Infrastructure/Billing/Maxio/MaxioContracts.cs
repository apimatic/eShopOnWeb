using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

// The subset of Maxio's JSON payloads this integration uses. Names map to snake_case (see MaxioApiClient).

public record MaxioSite(string Currency, bool RelationshipInvoicingEnabled);

public record MaxioProduct
{
    public long Id { get; init; }
    public string? Name { get; init; }
    public string? Handle { get; init; }
    public string? Description { get; init; }
    public long PriceInCents { get; init; }
    public int Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public bool? RequireCreditCard { get; init; }
    public DateTimeOffset? ArchivedAt { get; init; }
}

public record MaxioCustomer(long Id, string? Reference);

public record MaxioSubscription
{
    public long Id { get; init; }
    public string? State { get; init; }
    public string? Reference { get; init; }
    public string? Currency { get; init; }
    public long? ProductPriceInCents { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public DateTimeOffset? NextAssessmentAt { get; init; }
    public bool? CancelAtEndOfPeriod { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }

    /// <summary>Null on sites that allow subscriptions built purely from components.</summary>
    public MaxioProduct? Product { get; init; }
}

public record MaxioNewCustomer(string FirstName, string LastName, string Email, string Reference);

public record MaxioNewSubscription(string ProductHandle, long CustomerId, string Reference, string PaymentCollectionMethod);

internal record MaxioSiteEnvelope(MaxioSite Site);

internal record MaxioProductEnvelope(MaxioProduct Product);

internal record MaxioCustomerEnvelope(MaxioCustomer Customer);

internal record MaxioSubscriptionEnvelope(MaxioSubscription Subscription);

internal record MaxioNewCustomerEnvelope(MaxioNewCustomer Customer);

internal record MaxioNewSubscriptionEnvelope(MaxioNewSubscription Subscription);

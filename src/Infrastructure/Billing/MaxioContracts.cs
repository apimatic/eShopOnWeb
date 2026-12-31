using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

// The subset of the Maxio Advanced Billing wire format this integration uses (snake_case JSON).
// Reference: https://developers.maxio.com/http/advanced-billing-api

public record ProductEnvelope(MaxioProduct Product);

public record MaxioProduct
{
    public long Id { get; init; }
    public string? Name { get; init; }
    public string? Handle { get; init; }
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

public record CustomerEnvelope(MaxioCustomer Customer);

public record MaxioCustomer
{
    public long Id { get; init; }
}

public record CreateCustomerEnvelope(CreateMaxioCustomer Customer);

public record CreateMaxioCustomer(string FirstName, string LastName, string Email, string Reference);

public record SubscriptionEnvelope(MaxioSubscription Subscription);

public record MaxioSubscription
{
    public long Id { get; init; }
    public string State { get; init; } = "";
    public long? ProductPriceInCents { get; init; }
    public string? Currency { get; init; }
    public bool? CancelAtEndOfPeriod { get; init; }
    public DateTimeOffset? NextAssessmentAt { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }

    /// <summary>
    /// Null for subscriptions that were built from components only.
    /// </summary>
    public MaxioProduct? Product { get; init; }
}

public record CreateSubscriptionEnvelope(CreateMaxioSubscription Subscription);

public record CreateMaxioSubscription(string ProductHandle, long CustomerId, string Reference, string PaymentCollectionMethod);

using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>A billable plan (a Maxio Product) in the configured product family.</summary>
public sealed class MaxioPlan
{
    public required string Handle { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public int PriceInCents { get; init; }
    public int Interval { get; init; }
    public required string IntervalUnit { get; init; }
    public string? ProductFamilyHandle { get; init; }
}

/// <summary>The Maxio customer that corresponds to an eShopOnWeb user.</summary>
public sealed class MaxioCustomer
{
    public required long Id { get; init; }
    public required string Reference { get; init; }
    public string? Email { get; init; }
}

/// <summary>A Maxio subscription, expressed in catalog handles rather than reassignable ids.</summary>
public sealed class MaxioSubscription
{
    public required long Id { get; init; }
    public required string State { get; init; }
    public string? Reference { get; init; }
    public long CustomerId { get; init; }
    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }
    public int PriceInCents { get; init; }
    public DateTimeOffset? NextBillingAt { get; init; }
    public DateTimeOffset? PeriodEndsAt { get; init; }
    public string? PaymentCollectionMethod { get; init; }
}

/// <summary>The command sent to Maxio to create one subscription.</summary>
public sealed class MaxioCreateSubscriptionCommand
{
    public required long CustomerId { get; init; }
    public required string ProductHandle { get; init; }
    public required string SubscriptionReference { get; init; }
    public required string PaymentCollectionMethod { get; init; }
    public required string UniquenessToken { get; init; }
}

/// <summary>Result of a subscribe call, including whether this call created the record.</summary>
public sealed class SubscriptionResult
{
    public required MaxioSubscription Subscription { get; init; }
    public required bool CreatedNow { get; init; }
}

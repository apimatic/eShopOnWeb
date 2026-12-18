using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public sealed class SubscriptionPlan
{
    public long Id { get; init; }
    public string Handle { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string? Description { get; init; }
    public long PriceInCents { get; init; }
    public decimal Price => PriceInCents / 100m;
    public int Interval { get; init; }
    public string IntervalUnit { get; init; } = string.Empty;
    public bool RequireCreditCard { get; init; }
    public bool Archived { get; init; }
    public int? TrialInterval { get; init; }
    public string? TrialIntervalUnit { get; init; }
    public long? TrialPriceInCents { get; init; }
    public long? InitialChargeInCents { get; init; }
    public long? ProductFamilyId { get; init; }
    public string? ProductFamilyHandle { get; init; }
    public string? ProductFamilyName { get; init; }
}

public sealed class BillingCustomer
{
    public long Id { get; init; }
    public string FirstName { get; init; } = string.Empty;
    public string LastName { get; init; } = string.Empty;
    public string Email { get; init; } = string.Empty;
    public string? Reference { get; init; }
}

public sealed class CreateMaxioCustomerRequest
{
    public string FirstName { get; init; } = string.Empty;
    public string LastName { get; init; } = string.Empty;
    public string Email { get; init; } = string.Empty;
    public string Reference { get; init; } = string.Empty;
}

public sealed class CreateMaxioSubscriptionRequest
{
    public string ProductHandle { get; init; } = string.Empty;
    public long CustomerId { get; init; }
    public string Reference { get; init; } = string.Empty;
    public string UniquenessToken { get; init; } = string.Empty;
}

public sealed class BillingSubscription
{
    public long Id { get; init; }
    public string State { get; init; } = string.Empty;
    public long PriceInCents { get; init; }
    public string? Reference { get; init; }
    public long CustomerId { get; init; }
    public string? CustomerReference { get; init; }
    public long ProductId { get; init; }
    public string? ProductHandle { get; init; }
    public string? ProductName { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public DateTimeOffset? NextBillingDate { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? UpdatedAt { get; init; }
    public SubscriptionPlan? Plan { get; init; }
}

public sealed class SubscriptionUser
{
    public string Key { get; init; } = string.Empty;
    public string Email { get; init; } = string.Empty;
    public string FirstName { get; init; } = string.Empty;
    public string LastName { get; init; } = string.Empty;
}

public sealed class SubscribeResult
{
    public BillingSubscription Subscription { get; init; } = new();
    public bool AlreadySubscribed { get; init; }
}

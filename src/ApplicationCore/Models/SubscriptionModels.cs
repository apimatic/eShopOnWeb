using System;

namespace Microsoft.eShopWeb.ApplicationCore.Models;

public sealed class SubscriptionPlan
{
    public int Id { get; init; }
    public string Handle { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string? Description { get; init; }
    public int PriceInCents { get; init; }
    public decimal Price => PriceInCents / 100m;
    public int Interval { get; init; }
    public string IntervalUnit { get; init; } = string.Empty;
    public bool RequireCreditCard { get; init; }
    public bool Taxable { get; init; }
    public int? DefaultPricePointId { get; init; }
}

public sealed class SubscriptionDetails
{
    public int Id { get; init; }
    public int CustomerId { get; init; }
    public string ProductHandle { get; init; } = string.Empty;
    public string ProductName { get; init; } = string.Empty;
    public int PriceInCents { get; init; }
    public decimal Price => PriceInCents / 100m;
    public string? Currency { get; init; }
    public string State { get; init; } = string.Empty;
    public DateTimeOffset? NextAssessmentAt { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public string? Reference { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? ActivatedAt { get; init; }
}

public sealed class SubscriptionCreationResult
{
    public SubscriptionCreationResult(SubscriptionDetails subscription, bool created)
    {
        Subscription = subscription;
        Created = created;
    }

    public SubscriptionDetails Subscription { get; }
    public bool Created { get; }
}

public sealed class MaxioCustomer
{
    public int Id { get; init; }
    public string? Reference { get; init; }
    public string? Email { get; init; }
}

public sealed class MaxioCustomerRequest
{
    public string Reference { get; init; } = string.Empty;
    public string Email { get; init; } = string.Empty;
    public string FirstName { get; init; } = string.Empty;
    public string LastName { get; init; } = string.Empty;
    public string? Organization { get; init; }
}

public sealed class MaxioSubscriptionRequest
{
    public string ProductHandle { get; init; } = string.Empty;
    public int CustomerId { get; init; }
    public string Reference { get; init; } = string.Empty;
}

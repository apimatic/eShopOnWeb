using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>Identity of the eShopOnWeb user, resolved from the JWT by the API layer.</summary>
public sealed record SubscriptionIdentity(string UserKey, string Email, string DisplayName);

public sealed class SubscriptionPlanDto
{
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public int Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public string? PricePointName { get; set; }
    public string? PricePointHandle { get; set; }
    public string ProductFamilyHandle { get; set; } = string.Empty;
}

public sealed class SubscriptionDto
{
    public int Id { get; set; }
    public string? State { get; set; }
    public string? Reference { get; set; }
    public string PlanHandle { get; set; } = string.Empty;
    public string? PlanName { get; set; }
    public long PriceInCents { get; set; }
    public string? PricePointName { get; set; }
    public string? PricePointHandle { get; set; }
    public int Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? ActivatedAt { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public int CustomerId { get; set; }
    public string? CustomerReference { get; set; }

    /// <summary>True only when this call created the Maxio subscription.</summary>
    public bool Created { get; set; }
}

/// <summary>The requested plan (or configured family) has no subscribable Maxio product.</summary>
public sealed class SubscriptionPlanNotFoundException : Exception
{
    public SubscriptionPlanNotFoundException(string message) : base(message)
    {
    }
}

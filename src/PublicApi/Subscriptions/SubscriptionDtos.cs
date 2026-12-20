using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// A subscribeable plan, projected from a Maxio product in the configured family.
/// The stable identifier is the Maxio API handle, never the numeric id.
/// </summary>
public sealed class SubscriptionPlanDto
{
    public string Handle { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    public int PriceInCents { get; set; }

    public decimal Price => PriceInCents / 100m;

    public int Interval { get; set; }

    public string IntervalUnit { get; set; } = string.Empty;

    public bool RequiresPaymentMethod { get; set; }
}

/// <summary>
/// A subscription belonging to the current eShopOnWeb user.
/// </summary>
public sealed class SubscriptionDto
{
    public long Id { get; set; }

    public string Reference { get; set; } = string.Empty;

    public string PlanHandle { get; set; } = string.Empty;

    public string PlanName { get; set; } = string.Empty;

    public int PriceInCents { get; set; }

    public decimal Price => PriceInCents / 100m;

    public string State { get; set; } = string.Empty;

    public DateTimeOffset? NextBillingDate { get; set; }

    public DateTimeOffset? ActivatedAt { get; set; }

    public long MaxioCustomerId { get; set; }

    /// <summary>
    /// True when the request matched an existing subscription (e.g. a double-click)
    /// instead of creating a new one.
    /// </summary>
    public bool AlreadySubscribed { get; set; }
}

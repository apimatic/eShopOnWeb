using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A subscribable plan (Maxio product) exposed by the API.
/// </summary>
public class SubscriptionPlanDto
{
    /// <summary>Maxio product id. Note: Maxio reassigns numeric ids on re-seed; use Handle for stable references.</summary>
    public long Id { get; set; }

    /// <summary>Stable plan handle, e.g. "eshop-pro". Pass this to POST /api/subscriptions.</summary>
    public string Handle { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    /// <summary>Recurring price in the smallest currency unit (cents), e.g. 29900 = $299.00.</summary>
    public long PriceInCents { get; set; }

    /// <summary>Site currency code, e.g. "USD".</summary>
    public string? Currency { get; set; }

    /// <summary>Billing interval count, e.g. 1.</summary>
    public int Interval { get; set; }

    /// <summary>Billing interval unit, e.g. "month".</summary>
    public string? IntervalUnit { get; set; }

    /// <summary>Whether Maxio is configured to require a credit card for this plan.</summary>
    public bool RequireCreditCard { get; set; }

    public static SubscriptionPlanDto FromModel(MaxioPlan plan) => new()
    {
        Id = plan.Id,
        Handle = plan.Handle,
        Name = plan.Name,
        Description = plan.Description,
        PriceInCents = plan.PriceInCents,
        Currency = plan.Currency,
        Interval = plan.Interval,
        IntervalUnit = plan.IntervalUnit,
        RequireCreditCard = plan.RequireCreditCard
    };
}
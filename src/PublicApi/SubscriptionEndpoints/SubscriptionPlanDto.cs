using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A subscription plan offered by eShopOnWeb, projected from a Maxio product
/// in the configured product family.
/// </summary>
public class SubscriptionPlanDto
{
    /// <summary>The Maxio product id. Informational only — numeric ids are not stable across Maxio re-seeds.</summary>
    public long Id { get; set; }

    /// <summary>The stable Maxio product handle. Pass this as planHandle to POST /api/subscriptions.</summary>
    public string Handle { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    /// <summary>The recurring plan price, in integer cents.</summary>
    public int PriceInCents { get; set; }

    /// <summary>The numerical renewal interval (e.g. 1).</summary>
    public int Interval { get; set; }

    /// <summary>The renewal interval unit (month or day).</summary>
    public string? IntervalUnit { get; set; }

    /// <summary>The setup fee, in integer cents, if any.</summary>
    public int? InitialChargeInCents { get; set; }

    /// <summary>The trial price, in integer cents, if any.</summary>
    public int? TrialPriceInCents { get; set; }

    public int? TrialInterval { get; set; }

    public string? TrialIntervalUnit { get; set; }

    public bool Taxable { get; set; }

    public static SubscriptionPlanDto FromMaxio(MaxioPlanInfo plan) => new()
    {
        Id = plan.Id,
        Handle = plan.Handle,
        Name = plan.Name,
        Description = plan.Description,
        PriceInCents = plan.PriceInCents,
        Interval = plan.Interval,
        IntervalUnit = plan.IntervalUnit,
        InitialChargeInCents = plan.InitialChargeInCents,
        TrialPriceInCents = plan.TrialPriceInCents,
        TrialInterval = plan.TrialInterval,
        TrialIntervalUnit = plan.TrialIntervalUnit,
        Taxable = plan.Taxable,
    };
}
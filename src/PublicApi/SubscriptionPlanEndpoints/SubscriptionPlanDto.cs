using Microsoft.eShopWeb.ApplicationCore.Entities.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionPlanEndpoints;

/// <summary>
/// A subscription plan a shopper can enroll in.
/// </summary>
public class SubscriptionPlanDto
{
    public long Id { get; set; }

    /// <summary>
    /// Stable plan handle. Use this (not the numeric id) when subscribing,
    /// because handles survive catalog re-seeds.
    /// </summary>
    public string Handle { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    /// <summary>Recurring price, in integer cents.</summary>
    public long PriceInCents { get; set; }

    /// <summary>Recurring price as a decimal (same value as PriceInCents / 100).</summary>
    public decimal Price { get; set; }

    public int Interval { get; set; }

    /// <summary>Billing interval unit: month or day.</summary>
    public string IntervalUnit { get; set; } = string.Empty;

    /// <summary>Whether a payment method is required to enroll.</summary>
    public bool RequireCreditCard { get; set; }

    public bool Taxable { get; set; }

    /// <summary>One-time up-front charge, in integer cents, if any.</summary>
    public long? InitialChargeInCents { get; set; }

    public long? TrialPriceInCents { get; set; }

    public int? TrialInterval { get; set; }

    public string? TrialIntervalUnit { get; set; }

    public static SubscriptionPlanDto From(SubscriptionPlan plan) => new()
    {
        Id = plan.Id,
        Handle = plan.Handle,
        Name = plan.Name,
        Description = plan.Description,
        PriceInCents = plan.PriceInCents,
        Price = plan.PriceInCents / 100m,
        Interval = plan.Interval,
        IntervalUnit = plan.IntervalUnit,
        RequireCreditCard = plan.RequireCreditCard,
        Taxable = plan.Taxable,
        InitialChargeInCents = plan.InitialChargeInCents,
        TrialPriceInCents = plan.TrialPriceInCents,
        TrialInterval = plan.TrialInterval,
        TrialIntervalUnit = plan.TrialIntervalUnit
    };
}
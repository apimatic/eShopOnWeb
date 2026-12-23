using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanDto
{
    /// <summary>Stable identifier of the plan. Pass it to <c>POST api/subscriptions</c>.</summary>
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }

    /// <summary>Recurring price per billing period in the smallest currency unit.</summary>
    public long PriceInCents { get; set; }

    /// <summary>Recurring price per billing period in whole currency units.</summary>
    public decimal Price { get; set; }

    /// <summary>Length of the billing period, in <see cref="IntervalUnit"/>.</summary>
    public int Interval { get; set; }

    /// <summary><c>month</c> or <c>day</c>.</summary>
    public string IntervalUnit { get; set; } = string.Empty;

    public long? TrialPriceInCents { get; set; }
    public int? TrialInterval { get; set; }
    public string? TrialIntervalUnit { get; set; }

    /// <summary>One-off charge applied at signup, when the plan has one.</summary>
    public long? SetupFeeInCents { get; set; }

    /// <summary>
    /// True when the plan is configured in the billing system to ask for a payment method at
    /// signup. This API never handles card data: subscriptions it creates are billed by invoice.
    /// </summary>
    public bool RequiresPaymentMethod { get; set; }

    public static SubscriptionPlanDto From(SubscriptionPlan plan) => new()
    {
        Handle = plan.Handle,
        Name = plan.Name,
        Description = plan.Description,
        PriceInCents = plan.PriceInCents,
        Price = plan.PriceInCents / 100m,
        Interval = plan.Interval,
        IntervalUnit = plan.IntervalUnit,
        TrialPriceInCents = plan.TrialPriceInCents,
        TrialInterval = plan.TrialInterval,
        TrialIntervalUnit = plan.TrialIntervalUnit,
        SetupFeeInCents = plan.SetupFeeInCents,
        RequiresPaymentMethod = plan.RequiresPaymentMethod
    };
}

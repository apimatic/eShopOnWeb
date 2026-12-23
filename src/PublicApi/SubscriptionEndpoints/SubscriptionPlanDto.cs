using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanDto
{
    /// <summary>Billing-system id of the plan. Not stable across catalog re-seeds; use <see cref="Handle"/> to subscribe.</summary>
    public long Id { get; set; }

    /// <summary>Stable handle of the plan; pass it as <c>planHandle</c> to <c>POST /api/subscriptions</c>.</summary>
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }

    /// <summary>Recurring price in the smallest currency unit (cents).</summary>
    public long PriceInCents { get; set; }

    /// <summary>Recurring price in whole currency units, e.g. 299.00.</summary>
    public decimal Price { get; set; }

    /// <summary>Billing period length, in <see cref="IntervalUnit"/>s.</summary>
    public int Interval { get; set; }

    /// <summary>Billing period unit: <c>month</c> or <c>day</c>.</summary>
    public string IntervalUnit { get; set; } = string.Empty;

    public long? InitialChargeInCents { get; set; }
    public int? TrialInterval { get; set; }
    public string? TrialIntervalUnit { get; set; }
    public long? TrialPriceInCents { get; set; }

    /// <summary>True when the plan needs a payment method at signup and therefore cannot be subscribed to through this API.</summary>
    public bool RequiresPaymentMethod { get; set; }

    public static SubscriptionPlanDto From(SubscriptionPlan plan) => new()
    {
        Id = plan.Id,
        Handle = plan.Handle,
        Name = plan.Name,
        Description = plan.Description,
        PriceInCents = plan.PriceInCents,
        Price = plan.PriceInCents * 0.01m,
        Interval = plan.Interval,
        IntervalUnit = plan.IntervalUnit,
        InitialChargeInCents = plan.InitialChargeInCents,
        TrialInterval = plan.TrialInterval,
        TrialIntervalUnit = plan.TrialIntervalUnit,
        TrialPriceInCents = plan.TrialPriceInCents,
        RequiresPaymentMethod = plan.RequiresPaymentMethod
    };
}

using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanDto
{
    /// <summary>Billing-system id of the plan. Not stable across catalog re-seeds; use <see cref="Handle"/>.</summary>
    public long Id { get; set; }

    /// <summary>Stable key of the plan; pass it as <c>planHandle</c> when subscribing.</summary>
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }

    /// <summary>Recurring price per billing period, in major currency units.</summary>
    public decimal Price { get; set; }
    public long PriceInCents { get; set; }
    public string Currency { get; set; } = string.Empty;

    /// <summary>Length of one billing period, in <see cref="IntervalUnit"/>s.</summary>
    public int Interval { get; set; }
    public string IntervalUnit { get; set; } = string.Empty;

    public int? TrialInterval { get; set; }
    public string? TrialIntervalUnit { get; set; }
    public decimal? TrialPrice { get; set; }
    public decimal? SetupFee { get; set; }

    /// <summary>True when the plan cannot be subscribed to through this API because it needs a payment method.</summary>
    public bool RequiresPaymentMethod { get; set; }

    /// <summary>True for the plan used when a subscribe request does not name one.</summary>
    public bool IsDefault { get; set; }

    public static SubscriptionPlanDto From(SubscriptionPlan plan)
    {
        return new SubscriptionPlanDto
        {
            Id = plan.Id,
            Handle = plan.Handle,
            Name = plan.Name,
            Description = plan.Description,
            Price = Money.FromCents(plan.PriceInCents),
            PriceInCents = plan.PriceInCents,
            Currency = plan.Currency,
            Interval = plan.Interval,
            IntervalUnit = plan.IntervalUnit,
            TrialInterval = plan.TrialInterval,
            TrialIntervalUnit = plan.TrialIntervalUnit,
            TrialPrice = Money.FromCents(plan.TrialPriceInCents),
            SetupFee = Money.FromCents(plan.SetupFeeInCents),
            RequiresPaymentMethod = plan.RequiresPaymentMethod,
            IsDefault = plan.IsDefault
        };
    }
}

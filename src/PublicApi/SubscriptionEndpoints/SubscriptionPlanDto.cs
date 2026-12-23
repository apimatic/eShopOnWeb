using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanDto
{
    /// <summary>Billing-system id of the plan. Can change when the catalog is re-seeded; prefer <see cref="Handle"/>.</summary>
    public long Id { get; set; }

    /// <summary>Stable handle of the plan; pass it as <c>planHandle</c> to subscribe.</summary>
    public string? Handle { get; set; }

    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    /// <summary>Recurring price in minor units, exactly as held by the billing system.</summary>
    public long PriceInCents { get; set; }

    /// <summary><see cref="PriceInCents"/> expressed in major units.</summary>
    public decimal Price { get; set; }

    /// <summary>ISO 4217 currency code, when known.</summary>
    public string? Currency { get; set; }

    /// <summary>The plan renews every <see cref="Interval"/> <see cref="IntervalUnit"/>(s).</summary>
    public int Interval { get; set; }

    public string IntervalUnit { get; set; } = string.Empty;

    public long? SetupFeeInCents { get; set; }

    public int? TrialInterval { get; set; }

    public string? TrialIntervalUnit { get; set; }

    public long? TrialPriceInCents { get; set; }

    /// <summary>Whether the billing system requires a payment method at signup for this plan.</summary>
    public bool PaymentMethodRequired { get; set; }

    public static SubscriptionPlanDto From(SubscriptionPlan plan) => new()
    {
        Id = plan.Id,
        Handle = plan.Handle,
        Name = plan.Name,
        Description = plan.Description,
        PriceInCents = plan.PriceInCents,
        Price = Money.FromCents(plan.PriceInCents),
        Currency = plan.Currency,
        Interval = plan.Interval,
        IntervalUnit = plan.IntervalUnit,
        SetupFeeInCents = plan.SetupFeeInCents,
        TrialInterval = plan.TrialInterval,
        TrialIntervalUnit = plan.TrialIntervalUnit,
        TrialPriceInCents = plan.TrialPriceInCents,
        PaymentMethodRequired = plan.PaymentMethodRequired
    };
}

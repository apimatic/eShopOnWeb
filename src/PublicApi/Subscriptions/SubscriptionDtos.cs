namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>A subscribable plan, sourced from a product in the configured Maxio product family.</summary>
public sealed class SubscriptionPlanDto
{
    public string Handle { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string? Description { get; init; }
    public long PriceInCents { get; init; }
    public decimal Price => PriceInCents / 100m;
    public int Interval { get; init; }
    public string IntervalUnit { get; init; } = string.Empty;
    public string ProductFamilyHandle { get; init; } = string.Empty;
    public long ProductId { get; init; }
    public string? PricePointHandle { get; init; }
    public bool RequiresPaymentMethod { get; init; }
}

/// <summary>The confirmation returned after subscribing and by the "my subscriptions" endpoint.</summary>
public sealed class SubscriptionDto
{
    public long Id { get; init; }
    public string? Reference { get; init; }
    public string State { get; init; } = string.Empty;
    public string PlanHandle { get; init; } = string.Empty;
    public string PlanName { get; init; } = string.Empty;
    public long PriceInCents { get; init; }
    public decimal Price => PriceInCents / 100m;
    public string? Currency { get; init; }
    public int Interval { get; init; }
    public string IntervalUnit { get; init; } = string.Empty;

    /// <summary>
    /// Maxio's <c>next_assessment_at</c> - when the next payment assessment occurs.
    /// Falls back to <c>current_period_ends_at</c> when Maxio has no assessment scheduled.
    /// </summary>
    public string? NextBillingAt { get; init; }

    public string? CurrentPeriodEndsAt { get; init; }
    public string? ActivatedAt { get; init; }
    public string? CreatedAt { get; init; }
    public long CustomerId { get; init; }
    public string? CustomerReference { get; init; }
    public string? PaymentCollectionMethod { get; init; }
}

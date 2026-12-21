namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>A subscribe-able plan from the configured Maxio product family.</summary>
public sealed class SubscriptionPlanDto
{
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price { get; set; }
    public int Interval { get; set; }
    public string IntervalUnit { get; set; } = string.Empty;
    public string? PricePointHandle { get; set; }
    public bool RequiresPaymentMethod { get; set; }
    public bool CanSubscribeWithoutPaymentMethod => !RequiresPaymentMethod;
    public int? TrialInterval { get; set; }
    public string? TrialIntervalUnit { get; set; }
}

/// <summary>Confirmation of a Maxio subscription for the signed-in eShopOnWeb user.</summary>
public sealed class SubscriptionDto
{
    public int Id { get; set; }
    public string? Reference { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public string State { get; set; } = string.Empty;
    public long PriceInCents { get; set; }
    public decimal Price { get; set; }
    public string? Currency { get; set; }
    public int Interval { get; set; }
    public string IntervalUnit { get; set; } = string.Empty;
    public int? PricePointId { get; set; }
    public DateTimeOffset? NextBillingDateUtc { get; set; }
    public DateTimeOffset? ActivatedAtUtc { get; set; }
    public DateTimeOffset? CreatedAtUtc { get; set; }
    public int? MaxioCustomerId { get; set; }
}

/// <summary>The result of a subscribe call; <see cref="AlreadyExisted"/> is true for a repeated request.</summary>
public sealed record SubscribeResult(SubscriptionDto Subscription, bool AlreadyExisted);

/// <summary>Identity of the Maxio customer linked to the eShopOnWeb user.</summary>
public sealed class MaxioCustomerSummary
{
    public int Id { get; set; }
    public string? Reference { get; set; }
    public string Email { get; set; } = string.Empty;
}

/// <summary>All Maxio subscriptions belonging to the signed-in eShopOnWeb user.</summary>
public sealed record MySubscriptionsResult(
    MaxioCustomerSummary? Customer,
    IReadOnlyList<SubscriptionDto> Subscriptions);

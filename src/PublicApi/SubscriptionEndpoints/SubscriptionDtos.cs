using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>A plan offered through the configured Maxio product family.</summary>
public sealed class SubscriptionPlanDto
{
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public int PriceInCents { get; set; }
    public decimal Price { get; set; }
    public int Interval { get; set; }
    public string IntervalUnit { get; set; } = string.Empty;
    public string BillingInterval { get; set; } = string.Empty;
    public int? InitialChargeInCents { get; set; }
    public int? TrialInterval { get; set; }
    public string? TrialIntervalUnit { get; set; }
    public bool RequiresPaymentMethod { get; set; }
    public string? ProductFamilyHandle { get; set; }

    public static SubscriptionPlanDto FromMaxio(MaxioCatalogProduct product) => new()
    {
        Handle = product.Handle,
        Name = product.Name ?? product.Handle,
        Description = product.Description,
        PriceInCents = product.PriceInCents,
        Price = product.PriceInCents / 100m,
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit,
        BillingInterval = $"{product.Interval} {product.IntervalUnit}".Trim(),
        InitialChargeInCents = product.InitialChargeInCents,
        TrialInterval = product.TrialInterval,
        TrialIntervalUnit = product.TrialIntervalUnit,
        RequiresPaymentMethod = product.RequiresPaymentMethod,
        ProductFamilyHandle = product.ProductFamilyHandle
    };
}

/// <summary>Subscription state returned to the shopper. Dates are Maxio's own timestamps.</summary>
public sealed class SubscriptionDto
{
    public int Id { get; set; }
    public string State { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    public string PlanName { get; set; } = string.Empty;
    public int PriceInCents { get; set; }
    public decimal Price { get; set; }
    public string BillingInterval { get; set; } = string.Empty;
    public DateTimeOffset? NextBillingAt { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? ActivatedAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }

    public static SubscriptionDto FromMaxio(MaxioBillingSubscription subscription) => new()
    {
        Id = subscription.Id,
        State = subscription.State,
        PlanHandle = subscription.ProductHandle ?? string.Empty,
        PlanName = subscription.ProductName ?? subscription.ProductHandle ?? string.Empty,
        PriceInCents = subscription.PriceInCents,
        Price = subscription.PriceInCents / 100m,
        BillingInterval = subscription.ProductInterval is null
            ? string.Empty
            : $"{subscription.ProductInterval} {subscription.ProductIntervalUnit}".Trim(),
        NextBillingAt = subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
        CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
        ActivatedAt = subscription.ActivatedAt,
        ExpiresAt = subscription.ExpiresAt,
        CreatedAt = subscription.CreatedAt
    };
}

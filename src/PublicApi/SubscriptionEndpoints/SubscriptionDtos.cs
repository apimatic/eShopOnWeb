using System;
using Microsoft.eShopWeb.Infrastructure.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>A subscribable plan (Maxio product) offered by the configured product family.</summary>
public class SubscriptionPlanDto
{
    public string Handle { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    public long PriceInCents { get; set; }

    public decimal Price { get; set; }

    public int Interval { get; set; }

    public string? IntervalUnit { get; set; }

    public bool Taxable { get; set; }

    public bool RequireCreditCard { get; set; }

    public string? ProductFamilyHandle { get; set; }

    public static SubscriptionPlanDto FromProduct(MaxioProduct product) => new()
    {
        Handle = product.Handle ?? string.Empty,
        Name = product.Name ?? string.Empty,
        Description = product.Description,
        PriceInCents = product.PriceInCents,
        Price = product.PriceInCents / 100m,
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit,
        Taxable = product.Taxable,
        RequireCreditCard = product.RequireCreditCard,
        ProductFamilyHandle = product.ProductFamily?.Handle,
    };
}

/// <summary>A billable add-on component of the configured product family.</summary>
public class SubscriptionComponentDto
{
    public string Handle { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    /// <summary>One of "metered_component", "quantity_based_component", "on_off_component".</summary>
    public string? Kind { get; set; }

    public string? PricingScheme { get; set; }

    public string? UnitName { get; set; }

    public decimal? UnitPrice { get; set; }

    public bool Taxable { get; set; }

    public static SubscriptionComponentDto FromComponent(MaxioComponent component) => new()
    {
        Handle = component.Handle ?? string.Empty,
        Name = component.Name ?? string.Empty,
        Kind = component.Kind,
        PricingScheme = component.PricingScheme,
        UnitName = component.UnitName,
        UnitPrice = decimal.TryParse(component.UnitPrice, System.Globalization.NumberStyles.Number,
            System.Globalization.CultureInfo.InvariantCulture, out var unitPrice)
            ? unitPrice
            : null,
        Taxable = component.Taxable,
    };
}

/// <summary>A subscription (Maxio enrollment) as seen by the authenticated shopper.</summary>
public class SubscriptionDto
{
    public long Id { get; set; }

    /// <summary>Maxio state, e.g. "active", "trialing", "past_due", "canceled".</summary>
    public string? State { get; set; }

    public string? Reference { get; set; }

    public string? PlanHandle { get; set; }

    public string? PlanName { get; set; }

    public long PriceInCents { get; set; }

    public decimal Price { get; set; }

    public int? Interval { get; set; }

    public string? IntervalUnit { get; set; }

    public string? Currency { get; set; }

    /// <summary>The next billing date (Maxio's next_assessment_at).</summary>
    public DateTimeOffset? NextBillingDate { get; set; }

    public DateTimeOffset? CurrentPeriodStart { get; set; }

    public DateTimeOffset? CurrentPeriodEnd { get; set; }

    public DateTimeOffset? CreatedAt { get; set; }

    public DateTimeOffset? ActivatedAt { get; set; }

    public DateTimeOffset? CanceledAt { get; set; }

    public bool? CancelAtEndOfPeriod { get; set; }

    public string? PaymentCollectionMethod { get; set; }

    public long? CustomerId { get; set; }

    public string? CustomerReference { get; set; }

    public static SubscriptionDto FromSubscription(MaxioSubscription subscription)
    {
        var plan = subscription.Product;
        var priceInCents = subscription.ProductPriceInCents ?? plan?.PriceInCents ?? 0;

        return new SubscriptionDto
        {
            Id = subscription.Id,
            State = subscription.State,
            Reference = subscription.Reference,
            PlanHandle = plan?.Handle,
            PlanName = plan?.Name,
            PriceInCents = priceInCents,
            Price = priceInCents / 100m,
            Interval = plan?.Interval,
            IntervalUnit = plan?.IntervalUnit,
            Currency = subscription.Currency,
            NextBillingDate = subscription.NextAssessmentAt,
            CurrentPeriodStart = subscription.CurrentPeriodStartedAt,
            CurrentPeriodEnd = subscription.CurrentPeriodEndsAt,
            CreatedAt = subscription.CreatedAt,
            ActivatedAt = subscription.ActivatedAt,
            CanceledAt = subscription.CanceledAt,
            CancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod,
            PaymentCollectionMethod = subscription.PaymentCollectionMethod,
            CustomerId = subscription.Customer?.Id,
            CustomerReference = subscription.Customer?.Reference,
        };
    }
}
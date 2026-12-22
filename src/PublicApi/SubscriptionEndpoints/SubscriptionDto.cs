using System;
using Microsoft.eShopWeb.Infrastructure.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A Maxio subscription as shown to the shopper (plan, price, state, next billing date).
/// </summary>
public class SubscriptionDto
{
    public long Id { get; set; }

    /// <summary>Maxio subscription state (active, trialing, past_due, canceled, ...).</summary>
    public string? State { get; set; }

    /// <summary>Recurring price of the subscribed plan, in decimal units.</summary>
    public decimal? Price { get; set; }

    public long? ProductPricePointId { get; set; }
    public string? ProductPricePointType { get; set; }

    public DateTimeOffset? CurrentPeriodStartsAt { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }

    /// <summary>
    /// The next billing date: Maxio's next_assessment_at when present, otherwise the end of
    /// the current period.
    /// </summary>
    public DateTimeOffset? NextBillingAt { get; set; }

    public DateTimeOffset? ActivatedAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
    public bool? CancelAtEndOfPeriod { get; set; }
    public string? PaymentCollectionMethod { get; set; }

    public SubscriptionProductDto? Product { get; set; }

    public static SubscriptionDto FromSubscription(MaxioSubscription subscription)
    {
        return new SubscriptionDto
        {
            Id = subscription.Id,
            State = subscription.State,
            Price = subscription.ProductPriceInCents is long productPriceInCents ? productPriceInCents / 100m : null,
            ProductPricePointId = subscription.ProductPricePointId,
            ProductPricePointType = subscription.ProductPricePointType,
            CurrentPeriodStartsAt = subscription.CurrentPeriodStartedAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            NextBillingAt = subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            ActivatedAt = subscription.ActivatedAt,
            ExpiresAt = subscription.ExpiresAt,
            CreatedAt = subscription.CreatedAt,
            CanceledAt = subscription.CanceledAt,
            CancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod,
            PaymentCollectionMethod = subscription.PaymentCollectionMethod,
            Product = subscription.Product is null
                ? null
                : new SubscriptionProductDto
                {
                    Id = subscription.Product.Id,
                    Name = subscription.Product.Name,
                    Handle = subscription.Product.Handle
                }
        };
    }
}

/// <summary>
/// The plan (Maxio product) a <see cref="SubscriptionDto"/> belongs to.
/// </summary>
public class SubscriptionProductDto
{
    public long Id { get; set; }
    public string? Name { get; set; }
    public string? Handle { get; set; }
}
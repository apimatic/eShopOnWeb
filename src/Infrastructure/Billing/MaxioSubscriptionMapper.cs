using System;
using MaxioAdvancedBilling.Models;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.Infrastructure.Data.Billing;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

internal static class MaxioSubscriptionMapper
{
    public static CustomerSubscription Map(Subscription subscription)
    {
        var product = subscription.Product;
        return new CustomerSubscription(
            subscription.Id!.Value,
            subscription.Reference ?? string.Empty,
            product?.Handle ?? string.Empty,
            product?.Name ?? "Unavailable plan",
            subscription.ProductPriceInCents ?? product?.PriceInCents ?? 0,
            subscription.State?.Value ?? "unknown",
            subscription.CurrentPeriodEndsAt ?? subscription.NextAssessmentAt,
            subscription.NextAssessmentAt,
            product?.Interval ?? 0,
            product?.IntervalUnit?.Value ?? string.Empty);
    }

    public static void ApplySnapshot(MaxioSubscriptionLink link, Subscription subscription)
    {
        var mapped = Map(subscription);
        link.MaxioSubscriptionId = mapped.SubscriptionId;
        link.PlanHandle = string.IsNullOrWhiteSpace(mapped.PlanHandle)
            ? link.PlanHandle
            : mapped.PlanHandle;
        link.PlanName = mapped.PlanName;
        link.PriceInCents = mapped.PriceInCents;
        link.Interval = mapped.Interval;
        link.IntervalUnit = mapped.IntervalUnit;
        link.State = mapped.State;
        link.NextBillingDate = mapped.NextBillingDate;
        link.NextAssessmentAt = mapped.NextAssessmentAt;
    }
}

using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioMapping
{
    public static bool IsPaused(Subscription? subscription)
        => subscription?.State == SubscriptionState.OnHold || subscription?.State == SubscriptionState.Paused;

    public static bool IsActive(Subscription? subscription)
        => subscription?.State == SubscriptionState.Active || subscription?.State == SubscriptionState.Trialing;

    public static bool IsCanceled(Subscription? subscription)
        => subscription?.State == SubscriptionState.Canceled;

    public static PlanDto ToPlanDto(Product product)
    {
        var priceInCents = product.PriceInCents ?? 0;

        return new PlanDto
        {
            Id = product.Id ?? 0,
            Handle = product.Handle ?? string.Empty,
            Name = product.Name ?? string.Empty,
            PriceInCents = priceInCents,
            Price = priceInCents / 100m,
            Brand = product.ProductFamily?.Name ?? product.ProductFamily?.Handle ?? string.Empty,
            Interval = product.Interval,
            IntervalUnit = product.IntervalUnit?.ToString()
        };
    }

    public static SubscriptionDto ToSubscriptionDto(Subscription subscription)
    {
        return new SubscriptionDto
        {
            Id = subscription.Id ?? 0,
            State = subscription.State?.ToString(),
            ProductHandle = subscription.Product?.Handle,
            BalanceInCents = subscription.BalanceInCents,
            Paid = subscription.BalanceInCents is null ? null : subscription.BalanceInCents <= 0,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            NextAssessmentAt = subscription.NextAssessmentAt,
            CanceledAt = subscription.CanceledAt,
            CancellationMessage = subscription.CancellationMessage
        };
    }
}

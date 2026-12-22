using System.Globalization;
using Microsoft.eShopWeb.ApplicationCore.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionDtoMapper
{
    public static SubscriptionDto Map(MaxioSubscription subscription) => new SubscriptionDto
    {
        Id = subscription.Id,
        Reference = subscription.Reference,
        State = subscription.State,
        ProductHandle = subscription.ProductHandle,
        ProductName = subscription.ProductName,
        PriceInCents = subscription.ProductPriceInCents,
        FormattedPrice = subscription.ProductPriceInCents is { } price
            ? (price / 100m).ToString("C", CultureInfo.GetCultureInfo("en-US"))
            : null,
        Interval = subscription.ProductInterval,
        IntervalUnit = subscription.ProductIntervalUnit,
        NextBillingDate = subscription.CurrentPeriodEndsAt,
        NextAssessmentDate = subscription.NextAssessmentAt,
        CreatedAt = subscription.CreatedAt,
        ActivatedAt = subscription.ActivatedAt,
        CancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod,
        BalanceInCents = subscription.BalanceInCents
    };
}
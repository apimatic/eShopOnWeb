using System;
using System.Globalization;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Maps Maxio wire models to the API DTOs exposed by the subscription endpoints.
/// </summary>
internal static class SubscriptionMapper
{
    public static SubscriptionPlanDto ToDto(MaxioProduct product)
    {
        return new SubscriptionPlanDto
        {
            Id = product.Id,
            Name = product.Name,
            Handle = product.Handle,
            Description = product.Description,
            PriceInCents = product.PriceInCents,
            FormattedPrice = FormatPrice(product.PriceInCents),
            Interval = product.Interval,
            IntervalUnit = product.IntervalUnit,
            TrialPriceInCents = product.TrialPriceInCents,
            RequireCreditCard = product.RequireCreditCard,
            Taxable = product.Taxable,
            ProductFamilyHandle = product.ProductFamily?.Handle
        };
    }

    public static SubscriptionDto ToDto(MaxioSubscription subscription)
    {
        return new SubscriptionDto
        {
            Id = subscription.Id,
            State = subscription.State,
            ProductId = subscription.Product?.Id,
            ProductHandle = subscription.Product?.Handle,
            ProductName = subscription.Product?.Name,
            ProductPriceInCents = subscription.ProductPriceInCents,
            FormattedProductPrice = subscription.ProductPriceInCents.HasValue
                ? FormatPrice(subscription.ProductPriceInCents.Value)
                : null,
            Currency = subscription.Currency,
            CustomerId = subscription.Customer?.Id ?? subscription.CustomerId,
            CustomerEmail = subscription.Customer?.Email,
            CreatedAt = subscription.CreatedAt,
            ActivatedAt = subscription.ActivatedAt,
            CurrentPeriodStartedAt = subscription.CurrentPeriodStartedAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            NextBillingDate = subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            ExpiresAt = subscription.ExpiresAt
        };
    }

    private static string FormatPrice(long cents)
    {
        return "$" + (cents / 100m).ToString("0.00", CultureInfo.InvariantCulture);
    }
}
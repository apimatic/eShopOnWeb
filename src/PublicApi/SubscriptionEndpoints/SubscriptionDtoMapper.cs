using System.Globalization;
using Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Maps billing domain models to the endpoint DTOs, including the
/// human-friendly price/billing summaries.
/// </summary>
internal static class SubscriptionDtoMapper
{
    public static SubscriptionPlanDto Map(SubscriptionPlanInfo plan) => new()
    {
        Id = plan.Id,
        Handle = plan.Handle,
        Name = plan.Name,
        Description = plan.Description,
        PriceInCents = plan.PriceInCents,
        Price = FormatPrice(plan.PriceInCents),
        Interval = plan.Interval,
        IntervalUnit = plan.IntervalUnit,
        BillingSummary = FormatBilling(plan.PriceInCents, plan.Interval, plan.IntervalUnit),
        TrialPriceInCents = plan.TrialPriceInCents,
        TrialInterval = plan.TrialInterval,
        TrialIntervalUnit = plan.TrialIntervalUnit,
        InitialChargeInCents = plan.InitialChargeInCents,
        Taxable = plan.Taxable,
        RequireCreditCard = plan.RequireCreditCard,
        FamilyHandle = plan.FamilyHandle,
        FamilyName = plan.FamilyName
    };

    public static UserSubscriptionDto Map(UserSubscriptionInfo subscription) => new()
    {
        Id = subscription.Id,
        State = subscription.State,
        Reference = subscription.Reference,
        CustomerId = subscription.CustomerId,
        PlanHandle = subscription.PlanHandle,
        PlanName = subscription.PlanName,
        PriceInCents = subscription.PriceInCents,
        Price = subscription.PriceInCents is null ? null : FormatPrice(subscription.PriceInCents.Value),
        Interval = subscription.Interval,
        IntervalUnit = subscription.IntervalUnit,
        BillingSummary = subscription.PriceInCents is null
            ? null
            : FormatBilling(subscription.PriceInCents.Value, subscription.Interval ?? 1, subscription.IntervalUnit ?? string.Empty),
        NextBillingDate = subscription.NextBillingDate,
        CurrentPeriodStartedAt = subscription.CurrentPeriodStartedAt,
        CurrentPeriodEndedAt = subscription.CurrentPeriodEndedAt,
        CreatedAt = subscription.CreatedAt,
        ActivatedAt = subscription.ActivatedAt,
        CanceledAt = subscription.CanceledAt,
        TrialStartedAt = subscription.TrialStartedAt,
        TrialEndedAt = subscription.TrialEndedAt
    };

    public static string FormatPrice(long priceInCents) =>
        string.Format(CultureInfo.InvariantCulture, "${0:0.00}", priceInCents / 100m);

    public static string FormatBilling(long priceInCents, int interval, string intervalUnit)
    {
        if (interval <= 1 || string.IsNullOrEmpty(intervalUnit))
        {
            return $"{FormatPrice(priceInCents)} per {intervalUnit}";
        }

        return $"{FormatPrice(priceInCents)} per {interval} {Pluralize(intervalUnit, interval)}";
    }

    private static string Pluralize(string unit, int count) =>
        count == 1 ? unit : unit.TrimEnd('s') + "s";
}
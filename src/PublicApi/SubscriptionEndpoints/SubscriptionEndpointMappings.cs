using System.Security.Claims;
using Microsoft.eShopWeb.ApplicationCore.Models;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointMappings
{
    public static string? GetUserName(ClaimsPrincipal user)
    {
        if (user.Identity?.IsAuthenticated == true && !string.IsNullOrWhiteSpace(user.Identity.Name))
        {
            return user.Identity.Name.Trim();
        }

        var claimTypes = new[]
        {
            ClaimTypes.Name,
            "unique_name",
            "name",
            "preferred_username",
            "sub",
            ClaimTypes.NameIdentifier
        };

        foreach (var claimType in claimTypes)
        {
            var value = user.FindFirst(claimType)?.Value;
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return null;
    }

    public static string ResolveEmail(string userName)
    {
        var trimmed = userName.Trim();
        return trimmed.Contains('@') ? trimmed : $"{trimmed}@eshoponweb.local";
    }

    public static SubscriptionPlanDto ToDto(SubscriptionPlan plan)
    {
        return new SubscriptionPlanDto
        {
            Id = plan.Id,
            Handle = plan.Handle,
            Name = plan.Name,
            Description = plan.Description,
            PriceInCents = plan.PriceInCents,
            Price = plan.Price,
            Interval = plan.Interval,
            IntervalUnit = plan.IntervalUnit,
            PricePointId = plan.PricePointId,
            PricePointHandle = plan.PricePointHandle,
            PricePointName = plan.PricePointName,
            InitialChargeInCents = plan.InitialChargeInCents,
            TrialPriceInCents = plan.TrialPriceInCents,
            TrialInterval = plan.TrialInterval,
            TrialIntervalUnit = plan.TrialIntervalUnit,
            ExpirationInterval = plan.ExpirationInterval,
            ExpirationIntervalUnit = plan.ExpirationIntervalUnit,
            RequireCreditCard = plan.RequireCreditCard,
            Taxable = plan.Taxable
        };
    }

    public static SubscriptionDto ToDto(UserSubscription subscription)
    {
        return new SubscriptionDto
        {
            Id = subscription.Id,
            Reference = subscription.Reference,
            State = subscription.State,
            Plan = subscription.Plan is null ? null : ToDto(subscription.Plan),
            ProductId = subscription.ProductId,
            ProductHandle = subscription.ProductHandle,
            ProductName = subscription.ProductName,
            PriceInCents = subscription.PriceInCents,
            Price = subscription.Price,
            Currency = subscription.Currency,
            ProductPricePointId = subscription.ProductPricePointId,
            Interval = subscription.Interval,
            IntervalUnit = subscription.IntervalUnit,
            NextBillingDate = subscription.NextBillingDate,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            NextAssessmentAt = subscription.NextAssessmentAt,
            ActivatedAt = subscription.ActivatedAt,
            CreatedAt = subscription.CreatedAt,
            CurrentPeriodStartedAt = subscription.CurrentPeriodStartedAt,
            CanceledAt = subscription.CanceledAt,
            ExpiresAt = subscription.ExpiresAt,
            CustomerId = subscription.CustomerId,
            CustomerReference = subscription.CustomerReference,
            CustomerEmail = subscription.CustomerEmail,
            PaymentCollectionMethod = subscription.PaymentCollectionMethod
        };
    }
}

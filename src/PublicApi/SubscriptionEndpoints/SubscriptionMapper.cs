using Microsoft.eShopWeb.Infrastructure.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionMapper
{
    public static SubscriptionPlanDto ToDto(SubscriptionPlan plan) => new()
    {
        ProductId = plan.ProductId,
        Handle = plan.Handle,
        Name = plan.Name,
        Description = plan.Description,
        PricePointId = plan.PricePointId,
        PriceInCents = plan.PriceInCents,
        BillingInterval = plan.BillingInterval,
        RequiresPaymentMethod = plan.RequiresPaymentMethod
    };

    public static SubscriptionDto ToDto(SubscriptionView subscription) => new()
    {
        Id = subscription.Id,
        CustomerId = subscription.CustomerId,
        State = subscription.State,
        ProductId = subscription.ProductId,
        PlanHandle = subscription.PlanHandle,
        PlanName = subscription.PlanName,
        PriceInCents = subscription.PriceInCents,
        Currency = subscription.Currency,
        BillingInterval = subscription.BillingInterval,
        NextBillingAt = subscription.NextBillingAt,
        CreatedAt = subscription.CreatedAt,
        Reference = subscription.Reference
    };
}

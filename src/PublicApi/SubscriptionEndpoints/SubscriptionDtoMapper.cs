namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public static class SubscriptionDtoMapper
{
    public static SubscriptionDto Map(Infrastructure.Billing.SubscriptionDto source) => new()
    {
        Id = source.Id,
        State = source.State,
        Reference = source.Reference,
        PlanHandle = source.PlanHandle,
        PlanName = source.PlanName,
        PriceInCents = source.PriceInCents,
        PricePointName = source.PricePointName,
        PricePointHandle = source.PricePointHandle,
        Interval = source.Interval,
        IntervalUnit = source.IntervalUnit,
        NextBillingDate = source.NextBillingDate,
        ActivatedAt = source.ActivatedAt,
        CreatedAt = source.CreatedAt,
        CustomerId = source.CustomerId,
        CustomerReference = source.CustomerReference,
        Created = source.Created
    };
}

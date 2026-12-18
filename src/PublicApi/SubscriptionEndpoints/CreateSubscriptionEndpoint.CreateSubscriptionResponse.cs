using System;
using Microsoft.eShopWeb.PublicApi.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionResponse : BaseResponse
{
    public CreateSubscriptionResponse(Guid correlationId) : base(correlationId)
    {
    }

    public CreateSubscriptionResponse()
    {
    }

    public SubscriptionDto Subscription { get; set; } = new();

    public long CustomerId { get; set; }

    public string CustomerReference { get; set; } = string.Empty;

    public bool AlreadySubscribed { get; set; }

    public long SubscriptionId => Subscription.Id;

    public string PlanHandle => Subscription.PlanHandle;

    public string PlanName => Subscription.PlanName;

    public long PriceInCents => Subscription.PriceInCents;

    public decimal Price => Subscription.Price;

    public string State => Subscription.State;

    public DateTimeOffset? NextBillingDate => Subscription.NextBillingDate;
}

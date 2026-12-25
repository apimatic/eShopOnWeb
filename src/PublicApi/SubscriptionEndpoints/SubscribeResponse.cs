using System;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscribeResponse(Guid correlationId, SubscriptionSummary subscription) : BaseResponse(correlationId)
{
    public SubscriptionSummary Subscription { get; } = subscription;
}

using System;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscribeCommand : BaseRequest
{
    public BillingUser User { get; }
    public SubscribeRequest Request { get; }

    public SubscribeCommand(BillingUser user, SubscribeRequest request)
    {
        User = user;
        Request = request;
    }

    public SubscriptionPurchaseRequest ToPurchaseRequest()
    {
        return new SubscriptionPurchaseRequest(
            Request.PlanHandle ?? Request.ProductHandle,
            Request.PlanId ?? Request.ProductId,
            Request.PricePointHandle,
            Request.PricePointId);
    }
}

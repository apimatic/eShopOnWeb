using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionResponse : BaseResponse
{
    public CreateSubscriptionResponse(Guid correlationId) : base(correlationId)
    {
    }

    public CreateSubscriptionResponse()
    {
    }

    public bool Created { get; set; }
    public bool AlreadyExisted { get; set; }
    public SubscriptionCustomerDto? Customer { get; set; }
    public SubscriptionDto? Subscription { get; set; }
}

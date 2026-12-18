using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
    public string? ProductHandle { get; set; }
    public string? Plan { get; set; }

    public string ResolvePlanHandle()
    {
        if (!string.IsNullOrWhiteSpace(PlanHandle))
        {
            return PlanHandle;
        }

        if (!string.IsNullOrWhiteSpace(ProductHandle))
        {
            return ProductHandle;
        }

        if (!string.IsNullOrWhiteSpace(Plan))
        {
            return Plan;
        }

        return string.Empty;
    }
}

public class CreateSubscriptionResponse : BaseResponse
{
    public CreateSubscriptionResponse()
    {
    }

    public CreateSubscriptionResponse(Guid correlationId) : base(correlationId)
    {
    }

    public SubscriptionDto Subscription { get; set; } = new();
    public bool AlreadySubscribed { get; set; }
}

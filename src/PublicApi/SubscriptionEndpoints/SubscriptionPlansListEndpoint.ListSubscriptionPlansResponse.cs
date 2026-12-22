using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Request for the plan list. Carries no input; it exists for the endpoint contract.</summary>
public class SubscriptionPlansListRequest : BaseRequest
{
}

/// <summary>The plans offered by the configured Maxio product family.</summary>
public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse()
    {
    }

    public ListSubscriptionPlansResponse(System.Guid correlationId) : base(correlationId)
    {
    }

    public List<SubscriptionPlanDto> Plans { get; } = new();
}
using System.Collections.Generic;
using Microsoft.eShopWeb.PublicApi;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class ListSubscriptionPlansRequest : BaseRequest { }

public sealed class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse() { }

    public ListSubscriptionPlansResponse(System.Guid correlationId) : base(correlationId) { }

    public IReadOnlyList<SubscriptionPlanDto> Plans { get; set; } = new List<SubscriptionPlanDto>();
}

public sealed class CreateSubscriptionRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
}

public sealed class CreateSubscriptionResponse : BaseResponse
{
    public CreateSubscriptionResponse() { }

    public CreateSubscriptionResponse(System.Guid correlationId) : base(correlationId) { }

    public SubscriptionDto? Subscription { get; set; }
}

public sealed class ListMySubscriptionsRequest : BaseRequest { }

public sealed class ListMySubscriptionsResponse : BaseResponse
{
    public ListMySubscriptionsResponse() { }

    public ListMySubscriptionsResponse(System.Guid correlationId) : base(correlationId) { }

    public IReadOnlyList<SubscriptionDto> Subscriptions { get; set; } = new List<SubscriptionDto>();
}

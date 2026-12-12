using System;
using System.Threading;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>Handle of the plan to subscribe to, as returned by <c>GET /api/subscription-plans</c>.</summary>
    public string? PlanHandle { get; set; }
}

/// <summary>The request plus the caller context the endpoint resolved (JWT user, abort token).</summary>
public sealed record CreateSubscriptionCommand(CreateSubscriptionRequest Request, BillingUser User, CancellationToken CancellationToken);

public class CreateSubscriptionResponse : BaseResponse
{
    public CreateSubscriptionResponse(Guid correlationId) : base(correlationId)
    {
    }

    public CreateSubscriptionResponse()
    {
    }

    public SubscriptionSummary? Subscription { get; set; }

    /// <summary>True when this request created the subscription; false when it already existed.</summary>
    public bool Created { get; set; }
}

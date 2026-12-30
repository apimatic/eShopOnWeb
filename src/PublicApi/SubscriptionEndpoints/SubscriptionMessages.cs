using System;
using System.Collections.Generic;
using System.Threading;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public static class SubscriptionEndpointTags
{
    public const string Tag = "SubscriptionEndpoints";
}

/// <summary>JSON body of <c>POST /api/subscriptions</c> and <c>POST /api/subscriptions/{id}/switch</c>.</summary>
public class PlanSelectionRequestBody
{
    /// <summary>Handle of a plan returned by <c>GET /api/subscription-plans</c> (e.g. "basic-plan").</summary>
    public string? PlanHandle { get; set; }
}

public class ListSubscriptionPlansRequest : BaseRequest
{
    public ListSubscriptionPlansRequest(CancellationToken cancellationToken) => CancellationToken = cancellationToken;

    public CancellationToken CancellationToken { get; }
}

public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse(Guid correlationId) : base(correlationId)
    {
    }

    public ListSubscriptionPlansResponse()
    {
    }

    public List<SubscriptionPlan> Plans { get; set; } = new();

    /// <summary>False when the plan listing was cut short; more plans may exist.</summary>
    public bool IsComplete { get; set; }
}

public class CreateSubscriptionRequest : BaseRequest
{
    public CreateSubscriptionRequest(BillingCustomer caller, string? planHandle, CancellationToken cancellationToken)
    {
        Caller = caller;
        PlanHandle = planHandle;
        CancellationToken = cancellationToken;
    }

    public BillingCustomer Caller { get; }
    public string? PlanHandle { get; }
    public CancellationToken CancellationToken { get; }
}

public class ListMySubscriptionsRequest : BaseRequest
{
    public ListMySubscriptionsRequest(BillingCustomer caller, CancellationToken cancellationToken)
    {
        Caller = caller;
        CancellationToken = cancellationToken;
    }

    public BillingCustomer Caller { get; }
    public CancellationToken CancellationToken { get; }
}

public class ListMySubscriptionsResponse : BaseResponse
{
    public ListMySubscriptionsResponse(Guid correlationId) : base(correlationId)
    {
    }

    public ListMySubscriptionsResponse()
    {
    }

    public List<SubscriptionSummary> Subscriptions { get; set; } = new();
}

public class SwitchSubscriptionPlanRequest : BaseRequest
{
    public SwitchSubscriptionPlanRequest(BillingCustomer caller, int subscriptionId, string? planHandle, CancellationToken cancellationToken)
    {
        Caller = caller;
        SubscriptionId = subscriptionId;
        PlanHandle = planHandle;
        CancellationToken = cancellationToken;
    }

    public BillingCustomer Caller { get; }
    public int SubscriptionId { get; }
    public string? PlanHandle { get; }
    public CancellationToken CancellationToken { get; }
}

public class CancelSubscriptionRequest : BaseRequest
{
    public CancelSubscriptionRequest(BillingCustomer caller, int subscriptionId, CancellationToken cancellationToken)
    {
        Caller = caller;
        SubscriptionId = subscriptionId;
        CancellationToken = cancellationToken;
    }

    public BillingCustomer Caller { get; }
    public int SubscriptionId { get; }
    public CancellationToken CancellationToken { get; }
}

/// <summary>Response of subscribe, switch and cancel: the subscription as Maxio now holds it.</summary>
public class SubscriptionResponse : BaseResponse
{
    public SubscriptionResponse(Guid correlationId) : base(correlationId)
    {
    }

    public SubscriptionResponse()
    {
    }

    public SubscriptionSummary? Subscription { get; set; }

    /// <summary>Subscribe only (null otherwise): true when this request created the subscription, false when an
    /// existing live subscription to the same plan answered it.</summary>
    public bool? Created { get; set; }
}

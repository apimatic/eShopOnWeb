using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Threading;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Carries the authenticated shopper and the request's cancellation into a handler.</summary>
public abstract class SubscriptionRequestBase : BaseRequest
{
    [JsonIgnore]
    public BillingShopper Shopper { get; set; } = null!;

    [JsonIgnore]
    public CancellationToken CancellationToken { get; set; }
}

public class ListSubscriptionPlansRequest : BaseRequest
{
    [JsonIgnore]
    public CancellationToken CancellationToken { get; set; }
}

public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse(Guid correlationId) : base(correlationId) { }
    public ListSubscriptionPlansResponse() { }

    public List<SubscriptionPlanDto> Plans { get; set; } = new();

    /// <summary>True when the plan list was cut short by the read's page cap.</summary>
    public bool IsPartial { get; set; }
}

public class CreateSubscriptionRequest : SubscriptionRequestBase
{
    /// <summary>Handle of the plan to subscribe to (one returned by GET api/subscription-plans).</summary>
    public string PlanHandle { get; set; } = string.Empty;
}

public class SwitchSubscriptionPlanRequest : SubscriptionRequestBase
{
    [JsonIgnore]
    public int SubscriptionId { get; set; }

    /// <summary>Handle of the plan to move to (one returned by GET api/subscription-plans).</summary>
    public string PlanHandle { get; set; } = string.Empty;
}

public class CancelSubscriptionRequest : SubscriptionRequestBase
{
    public CancelSubscriptionRequest(int subscriptionId) => SubscriptionId = subscriptionId;

    public int SubscriptionId { get; }
}

public class ListMySubscriptionsRequest : SubscriptionRequestBase
{
}

public class SubscriptionResponse : BaseResponse
{
    public SubscriptionResponse(Guid correlationId) : base(correlationId) { }
    public SubscriptionResponse() { }

    public SubscriptionDto Subscription { get; set; } = null!;
}

public class ListMySubscriptionsResponse : BaseResponse
{
    public ListMySubscriptionsResponse(Guid correlationId) : base(correlationId) { }
    public ListMySubscriptionsResponse() { }

    public List<SubscriptionDto> Subscriptions { get; set; } = new();

    /// <summary>True when the billing provider's list may have been cut short.</summary>
    public bool IsPartial { get; set; }
}

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Body of POST /api/subscriptions.</summary>
public class SubscribeRequest : BaseRequest
{
    public string PlanHandle { get; set; } = string.Empty;
    /// <summary>Set by the endpoint from the JWT, never from the body.</summary>
    public string UserName { get; set; } = string.Empty;
}

/// <summary>Body of POST /api/subscriptions/{id}/switch.</summary>
public class SwitchSubscriptionRequest : BaseRequest
{
    public string PlanHandle { get; set; } = string.Empty;
    public int SubscriptionId { get; set; }
    public string UserName { get; set; } = string.Empty;
}

public class CancelSubscriptionRequest : BaseRequest
{
    public int SubscriptionId { get; set; }
    public string UserName { get; set; } = string.Empty;
}

public class MySubscriptionsRequest : BaseRequest
{
    public string UserName { get; set; } = string.Empty;
}

public class SubscriptionPlansRequest : BaseRequest
{
}

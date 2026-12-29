namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public class SubscribeBody
{
    public string? PlanHandle { get; set; }
}

public class SubscriptionPlansRequest : BaseRequest { }
public class MySubscriptionsRequest : BaseRequest { public string? UserName { get; init; } }
public class SubscribeRequest : BaseRequest { public string? UserName { get; init; } public string? PlanHandle { get; init; } }
public class SwitchSubscriptionRequest : BaseRequest { public string? UserName { get; init; } public int SubscriptionId { get; init; } public string? PlanHandle { get; init; } }
public class CancelSubscriptionApiRequest : BaseRequest { public string? UserName { get; init; } public int SubscriptionId { get; init; } }

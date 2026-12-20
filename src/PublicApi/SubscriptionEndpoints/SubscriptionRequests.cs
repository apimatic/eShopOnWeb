using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Identity is taken from the JWT only; these values are never bound from the body.</summary>
public sealed class SubscriptionPlanListRequest : BaseRequest
{
    public SubscriptionPlanListRequest(string userKey) => UserKey = userKey;

    public string UserKey { get; }
}

public sealed class MySubscriptionListRequest : BaseRequest
{
    public MySubscriptionListRequest(string userKey) => UserKey = userKey;

    public string UserKey { get; }
}

public sealed class SubscriptionCommand : BaseRequest
{
    public SubscriptionCommand(string userKey, string productHandle, Guid correlationId)
    {
        UserKey = userKey;
        ProductHandle = productHandle;
        _correlationId = correlationId;
    }

    public string UserKey { get; }
    public string ProductHandle { get; }
}

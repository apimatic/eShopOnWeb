using System;
using System.Collections.Generic;
using System.Threading;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>The caller context for listing the caller's own subscriptions.</summary>
public sealed class ListMySubscriptionsCommand : BaseRequest
{
    public ListMySubscriptionsCommand(BillingUser user, CancellationToken cancellationToken)
    {
        User = user;
        CancellationToken = cancellationToken;
    }

    public BillingUser User { get; }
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

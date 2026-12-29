using System.Collections.Generic;
using System.Threading;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class PlanHandleBody
{
    /// <summary>Handle of the plan (as returned by GET /api/subscription-plans).</summary>
    public string? PlanHandle { get; set; }
}

public class SubscriptionCall
{
    public string? UserName { get; set; }
    public int SubscriptionId { get; set; }
    public string? PlanHandle { get; set; }
    public CancellationToken Ct { get; set; }
}

public class ListPlansResponse
{
    public List<PlanDto> Plans { get; set; } = new();
}

public class ListSubscriptionsResponse
{
    public List<SubscriptionDto> Subscriptions { get; set; } = new();
}

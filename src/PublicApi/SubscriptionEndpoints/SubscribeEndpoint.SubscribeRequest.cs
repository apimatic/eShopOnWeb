using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscribeRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
    public string? ProductHandle { get; set; }
    public string? Plan { get; set; }
    public string? Handle { get; set; }

    public string ResolvePlanHandle()
    {
        return (PlanHandle ?? ProductHandle ?? Plan ?? Handle ?? string.Empty).Trim();
    }
}

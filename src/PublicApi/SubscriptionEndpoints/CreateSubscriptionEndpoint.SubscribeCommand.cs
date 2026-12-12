using System.Threading;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>The resolved subscribe request: who (from the token) and what (from the body).</summary>
public class SubscribeCommand : BaseRequest
{
    public SubscribeCommand(Subscriber subscriber, string? planHandle, CancellationToken requestAborted)
    {
        Subscriber = subscriber;
        PlanHandle = planHandle;
        RequestAborted = requestAborted;
    }

    public Subscriber Subscriber { get; }
    public string? PlanHandle { get; }
    public CancellationToken RequestAborted { get; }
}

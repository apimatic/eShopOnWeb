using System.Threading;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Request carrying the token-derived caller. Identity never comes from the body or route.</summary>
public class CallerRequest : BaseRequest
{
    public string UserName { get; init; } = "";
    public CancellationToken Ct { get; init; }
}

public class SubscribeRequest : CallerRequest
{
    public string? PlanHandle { get; init; }
}

public class SwitchSubscriptionRequest : CallerRequest
{
    public int SubscriptionId { get; init; }
    public string? PlanHandle { get; init; }
}

public class CancelMySubscriptionRequest : CallerRequest
{
    public int SubscriptionId { get; init; }
}

public static class CallerExtensions
{
    public static string UserNameOf(this System.Security.Claims.ClaimsPrincipal user) =>
        user.FindFirst(System.Security.Claims.ClaimTypes.Name)?.Value ?? "";
}

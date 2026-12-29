using System.Security.Claims;
using System.Threading;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>JSON body of POST /api/subscriptions and POST /api/subscriptions/{id}/switch.</summary>
public class PlanHandleBody
{
    public string? PlanHandle { get; set; }
}

public class SubscriptionRequest : BaseRequest
{
    public string UserName { get; init; } = string.Empty;
    public int SubscriptionId { get; init; }
    public string? PlanHandle { get; init; }
    public CancellationToken CancellationToken { get; init; }

    public static string RequireUserName(ClaimsPrincipal user) =>
        user.Identity?.Name is { Length: > 0 } name
            ? name
            : throw new Maxio.SubscriptionException(401, "The token carries no user identity.");
}

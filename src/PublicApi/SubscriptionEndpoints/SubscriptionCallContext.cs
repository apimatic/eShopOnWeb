using System.Security.Claims;
using System.Threading;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Per-request inputs shared by the subscription endpoints, bound with <c>[AsParameters]</c>:
/// the caller (from the JWT), the billing service and the request-aborted token.
/// </summary>
public record SubscriptionCallContext(ClaimsPrincipal User, ISubscriptionBillingService Billing, CancellationToken CancellationToken)
{
    /// <summary>The caller's eShopOnWeb user name — taken from the token, never from the request body.</summary>
    public string? UserName => string.IsNullOrWhiteSpace(User.Identity?.Name) ? null : User.Identity!.Name;
}

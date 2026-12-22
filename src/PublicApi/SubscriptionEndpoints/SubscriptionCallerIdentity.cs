using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Extracts the caller's stable identity from the JWT. The eShopOnWeb token carries the
/// username in the Name claim (see IdentityTokenClaimService), which is used as the key
/// for the Maxio customer reference and the subscription mapping.
/// </summary>
internal static class SubscriptionCallerIdentity
{
    public static string? GetCallerIdentity(ClaimsPrincipal? user)
    {
        if (user?.Identity?.Name is { Length: > 0 } name)
        {
            return name;
        }

        return user?.FindFirst(ClaimTypes.Name)?.Value
            ?? user?.FindFirst("unique_name")?.Value
            ?? user?.FindFirst("name")?.Value;
    }
}
using System;
using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointHelpers
{
    /// <summary>Identity comes exclusively from the validated JWT; never from the request body.</summary>
    public static SubscriptionIdentity? TryGetIdentity(ClaimsPrincipal? principal)
    {
        if (principal?.Identity?.IsAuthenticated != true)
        {
            return null;
        }

        try
        {
            return SubscriptionIdentity.FromClaimsPrincipal(principal);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }
}

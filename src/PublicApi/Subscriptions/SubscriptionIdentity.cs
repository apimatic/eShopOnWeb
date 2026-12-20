using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// The Maxio customer <c>reference</c> is the stable eShopOnWeb username carried
/// in the JWT (see IdentityTokenClaimService). Using the reference — rather than
/// a local database row — keeps Maxio the system of record and makes lookups
/// work across app restarts and the in-memory database.
/// </summary>
public static class SubscriptionIdentity
{
    public static string? CustomerReferenceFrom(ClaimsPrincipal? user)
    {
        var reference = user?.FindFirst(ClaimTypes.Name)?.Value
                        ?? user?.Identity?.Name;
        return string.IsNullOrWhiteSpace(reference) ? null : reference;
    }
}

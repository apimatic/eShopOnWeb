using System;
using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Extracts the caller's stable application identifier from the verified JWT.
/// eShopOnWeb tokens carry the user name (which is the user's email address)
/// in the standard name claim; that value is used as the Maxio customer reference.
/// </summary>
internal static class AuthenticatedUser
{
    public static string? GetReference(ClaimsPrincipal user)
    {
        var reference = user.FindFirst(ClaimTypes.Name)?.Value
            ?? user.FindFirst("unique_name")?.Value
            ?? user.Identity?.Name;

        return string.IsNullOrWhiteSpace(reference) ? null : reference.Trim();
    }

    public static string? GetEmail(ClaimsPrincipal user)
    {
        var email = user.FindFirst(ClaimTypes.Email)?.Value;

        return string.IsNullOrWhiteSpace(email) ? GetReference(user) : email.Trim();
    }
}
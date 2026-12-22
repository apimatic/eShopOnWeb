using System;
using System.Security.Claims;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Maps the authenticated caller onto a billing-system customer.
/// </summary>
/// <remarks>
/// The caller's identity is taken from the access token, never from the request body. The app's
/// user name is used as the billing-system customer reference: it is the identity the rest of
/// eShopOnWeb already keys per-user state on (for example baskets), and unlike a database id it
/// stays stable across restarts of the in-memory development database.
/// </remarks>
internal static class SubscriptionCustomerFactory
{
    public static BillingCustomer FromPrincipal(ClaimsPrincipal principal)
    {
        var userName = ResolveUserName(principal);

        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new InvalidOperationException(
                "The access token does not identify a user, so a billing customer cannot be resolved.");
        }

        var reference = userName.Trim();
        var (firstName, lastName) = SplitName(reference);

        return new BillingCustomer
        {
            Reference = reference,
            Email = reference,
            FirstName = firstName,
            LastName = lastName
        };
    }

    private static string? ResolveUserName(ClaimsPrincipal principal)
    {
        var identityName = principal.Identity?.Name;
        if (!string.IsNullOrWhiteSpace(identityName))
        {
            return identityName;
        }

        // Fall back to the raw claims: depending on how the token was issued the user name may
        // only be present under its XML or JWT claim type.
        return principal.FindFirst(ClaimTypes.Name)?.Value
               ?? principal.FindFirst("unique_name")?.Value
               ?? principal.FindFirst(ClaimTypes.Email)?.Value;
    }

    /// <summary>
    /// Derives display names from the user name. eShopOnWeb accounts carry no separate name, so
    /// the local part of the address is used as the given name.
    /// </summary>
    private static (string FirstName, string LastName) SplitName(string userName)
    {
        var separator = userName.IndexOf('@');
        var localPart = separator > 0 ? userName[..separator] : userName;

        return (localPart, "Customer");
    }
}
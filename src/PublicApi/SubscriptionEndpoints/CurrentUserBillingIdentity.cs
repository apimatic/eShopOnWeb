using System;
using System.Security.Claims;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Resolves the authenticated caller (from the JWT) into the Maxio customer identity.
/// eShopOnWeb users are identified by their user name, which is their e-mail address;
/// Maxio requires a first/last name, which is derived from the e-mail local part when the
/// storefront does not collect one.
/// </summary>
internal static class CurrentUserBillingIdentity
{
    public static MaxioCustomerIdentity? Resolve(ClaimsPrincipal principal)
    {
        var userName = principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            userName = principal.FindFirst(ClaimTypes.Name)?.Value;
        }

        if (string.IsNullOrWhiteSpace(userName))
        {
            return null;
        }

        var email = principal.FindFirst(ClaimTypes.Email)?.Value;
        if (string.IsNullOrWhiteSpace(email))
        {
            email = userName.Contains('@', StringComparison.Ordinal)
                ? userName
                : $"{userName}@eshoponweb.local";
        }

        var (firstName, lastName) = DeriveNames(email);
        return new MaxioCustomerIdentity(userName, email, firstName, lastName);
    }

    private static (string FirstName, string LastName) DeriveNames(string email)
    {
        var localPart = email.Split('@')[0];
        var segments = localPart.Split(new[] { '.', '_' }, StringSplitOptions.RemoveEmptyEntries);

        if (segments.Length >= 2)
        {
            return (Capitalize(segments[0]), Capitalize(string.Join(" ", segments[1..])));
        }

        return (Capitalize(localPart), "User");
    }

    private static string Capitalize(string value) =>
        string.IsNullOrEmpty(value) ? value : char.ToUpperInvariant(value[0]) + value[1..];
}
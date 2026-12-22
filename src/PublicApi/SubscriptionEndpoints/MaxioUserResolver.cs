using System;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Maxio;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Resolves the authenticated eShopOnWeb user (from the JWT) into the Maxio customer
/// identity used by the Maxio billing service.
/// </summary>
/// <remarks>
/// The Maxio customer <c>reference</c> is derived from the user's (unique, immutable-in-practice)
/// user name rather than the database-generated user id, so the mapping survives Identity
/// database restarts (e.g. the in-memory provider) and the same shopper always maps to the
/// same Maxio customer — which is what makes the subscribe flow idempotent.
/// </remarks>
internal static class MaxioUserResolver
{
    public static async Task<MaxioCustomerInfo> ResolveAsync(UserManager<ApplicationUser> userManager, ClaimsPrincipal principal)
    {
        var userName = principal.FindFirst(ClaimTypes.Name)?.Value
                       ?? principal.FindFirst("unique_name")?.Value
                       ?? principal.FindFirst("name")?.Value
                       ?? principal.Identity?.Name;

        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new UnauthorizedAccessException("The access token does not contain a user name.");
        }

        var user = await userManager.FindByNameAsync(userName);
        if (user is null)
        {
            throw new UnauthorizedAccessException($"User '{userName}' from the access token was not found.");
        }

        var (firstName, lastName) = SplitName(user.Email ?? user.UserName ?? userName);

        return new MaxioCustomerInfo(
            Reference: $"{MaxioCustomerInfo.ReferencePrefix}-{userName}",
            FirstName: firstName,
            LastName: lastName,
            Email: user.Email ?? $"{userName}@localhost");
    }

    /// <summary>
    /// Derives a display first/last name from the user's e-mail local part or user name
    /// (IdentityUser has no separate name fields in this app).
    /// </summary>
    private static (string FirstName, string LastName) SplitName(string seed)
    {
        var localPart = seed.Contains('@') ? seed.Split('@')[0] : seed;
        var parts = localPart
            .Split(new[] { '.', '_', '-', ' ' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(p => char.ToUpperInvariant(p[0]) + p[1..])
            .ToList();

        return parts.Count switch
        {
            0 => (seed, "User"),
            1 => (parts[0], parts[0]),
            _ => (parts[0], parts[^1])
        };
    }
}
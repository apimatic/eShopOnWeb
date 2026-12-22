using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// The authenticated shopper, in the shape the Maxio billing integration needs.
/// </summary>
/// <param name="Reference">Stable identifier used as the Maxio customer reference.</param>
/// <param name="Email">Shopper email address (required by Maxio).</param>
/// <param name="FirstName">Derived first name (required by Maxio).</param>
/// <param name="LastName">Derived last name (required by Maxio).</param>
public sealed record Shopper(string Reference, string Email, string FirstName, string LastName);

/// <summary>
/// Resolves the caller of a JWT-authenticated endpoint (the user name carried by the token)
/// into a <see cref="Shopper"/> for the Maxio billing integration.
/// </summary>
public class ShopperResolver
{
    private readonly UserManager<ApplicationUser> _userManager;

    public ShopperResolver(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    /// <summary>
    /// Returns the shopper for the authenticated principal, or null when the token does not
    /// carry a user name or the user no longer exists.
    /// </summary>
    public async Task<Shopper?> ResolveAsync(ClaimsPrincipal principal)
    {
        var userName = GetUserName(principal);
        if (string.IsNullOrWhiteSpace(userName))
        {
            return null;
        }

        var user = await _userManager.FindByNameAsync(userName);
        if (user is null)
        {
            return null;
        }

        var email = string.IsNullOrWhiteSpace(user.Email) ? user.UserName! : user.Email!;
        var (firstName, lastName) = SplitName(userName);

        // The Maxio customer reference is the eShopOnWeb user name: it is unique per user and
        // stable across application restarts (unlike database-generated ids, which the
        // in-memory provider re-creates on every run). Maxio enforces uniqueness of the
        // reference, which is what makes customer creation idempotent.
        return new Shopper(user.UserName!, email, firstName, lastName);
    }

    private static string? GetUserName(ClaimsPrincipal principal)
    {
        // The token issued by /api/authenticate carries the user name in ClaimTypes.Name,
        // which the JWT handler materializes as the "unique_name" claim on the wire.
        return principal.FindFirst(ClaimTypes.Name)?.Value
               ?? principal.FindFirst("unique_name")?.Value
               ?? principal.FindFirst(ClaimTypes.Upn)?.Value
               ?? principal.Identity?.Name;
    }

    /// <summary>
    /// Derives a first/last name pair from the user name. eShopOnWeb identities carry no
    /// separate name fields, but Maxio requires non-blank first and last names on customers.
    /// </summary>
    internal static (string FirstName, string LastName) SplitName(string userName)
    {
        var localPart = userName.Split('@')[0];
        var parts = Regex.Split(localPart, @"[._\-]+")
            .Where(part => !string.IsNullOrWhiteSpace(part))
            .ToArray();

        var firstName = parts.Length > 0 ? parts[0] : localPart;
        var lastName = parts.Length > 1 ? string.Join(" ", parts.Skip(1)) : firstName;
        return (firstName, lastName);
    }
}
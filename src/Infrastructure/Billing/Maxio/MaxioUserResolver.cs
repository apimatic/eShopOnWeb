using System;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Resolves the authenticated caller into a <see cref="MaxioUserProfile"/>.
/// The JWT issued by eShopOnWeb carries the account user name (and, for tokens
/// issued since the subscription feature landed, the stable user id); older or
/// externally-produced tokens may carry only the user name. Both are supported:
/// the user is looked up by id when possible, otherwise by user name.
/// </summary>
public class MaxioUserResolver : IMaxioUserResolver
{
    // Candidate claim types for the stable user id, in priority order.
    private static readonly string[] UserIdClaimTypes =
    {
        ClaimTypes.NameIdentifier,
        "nameid",
        "sub",
    };

    // Candidate claim types for the account user name, in priority order.
    private static readonly string[] UserNameClaimTypes =
    {
        ClaimTypes.Name,
        "unique_name",
        "name",
    };

    private readonly UserManager<ApplicationUser> _userManager;

    public MaxioUserResolver(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager ?? throw new ArgumentNullException(nameof(userManager));
    }

    public async Task<MaxioUserProfile?> ResolveAsync(ClaimsPrincipal principal, CancellationToken cancellationToken = default)
    {
        if (principal?.Identity is null || !principal.Identity.IsAuthenticated)
        {
            return null;
        }

        ApplicationUser? user = null;

        var userId = FindFirstClaimValue(principal, UserIdClaimTypes);
        if (!string.IsNullOrWhiteSpace(userId))
        {
            user = await _userManager.FindByIdAsync(userId);
        }

        if (user is null)
        {
            var userName = FindFirstClaimValue(principal, UserNameClaimTypes) ?? principal.Identity.Name;
            if (!string.IsNullOrWhiteSpace(userName))
            {
                user = await _userManager.FindByNameAsync(userName);
            }
        }

        if (user is null)
        {
            return null;
        }

        var email = user.Email ?? user.UserName;
        if (string.IsNullOrWhiteSpace(email))
        {
            // Maxio requires a customer email; without one we cannot provision.
            return null;
        }

        var (firstName, lastName) = DeriveName(email);

        return new MaxioUserProfile(user.Id, user.UserName, email, firstName, lastName);
    }

    private static string? FindFirstClaimValue(ClaimsPrincipal principal, string[] claimTypes)
    {
        foreach (var claimType in claimTypes)
        {
            var value = principal.FindFirst(claimType)?.Value;
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return null;
    }

    /// <summary>
    /// eShopOnWeb accounts are email-based and carry no separate first/last
    /// name, so the Maxio customer name is derived deterministically from the
    /// local part of the email (or the user name as fallback): it is split on
    /// '.', '_' and '-', and capitalized. A single-token name is used for both
    /// the first and last name.
    /// </summary>
    internal static (string FirstName, string LastName) DeriveName(string email)
    {
        var source = email;

        var at = source.IndexOf('@');
        if (at > 0)
        {
            source = source.Substring(0, at);
        }

        source = source
            .Replace('.', ' ')
            .Replace('_', ' ')
            .Replace('-', ' ')
            .Trim();

        var parts = source.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        if (parts.Length == 0)
        {
            // Defensive fallback; unreachable for well-formed account names.
            return (Capitalize("eshop"), Capitalize("shopper"));
        }

        var firstName = Capitalize(parts[0]);
        var lastName = parts.Length > 1
            ? string.Join(" ", parts[1..].Select(Capitalize))
            : firstName;

        return (firstName, lastName);
    }

    private static string Capitalize(string value)
    {
        return string.IsNullOrEmpty(value)
            ? value
            : char.ToUpperInvariant(value[0]) + value.Substring(1);
    }
}
using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Resolves the calling application user from the JWT-authenticated request.
/// The token carries the user's name; the billing customer reference is the
/// (stable, unique) user name so that subscriptions survive app restarts and
/// repeated sign-in.
/// </summary>
internal static class SubscriptionCaller
{
    public sealed record CallerInfo(string Reference, string Email, string FirstName, string LastName);

    public static async Task<CallerInfo?> ResolveAsync(HttpContext httpContext, UserManager<ApplicationUser> userManager)
    {
        var principal = httpContext.User;
        if (principal?.Identity?.IsAuthenticated != true)
        {
            return null;
        }

        var userName = principal.FindFirst(ClaimTypes.Name)?.Value
                       ?? principal.FindFirst("unique_name")?.Value
                       ?? principal.Identity.Name;

        if (string.IsNullOrWhiteSpace(userName))
        {
            return null;
        }

        var user = await userManager.FindByNameAsync(userName);

        // Prefer the persisted Identity record; fall back to the token claims if the
        // user is no longer in the store (e.g. an in-memory database was re-seeded).
        var email = user?.Email ?? userName;
        var reference = user?.UserName ?? userName;
        var (firstName, lastName) = SplitDisplayName(email);

        return new CallerInfo(reference, email, firstName, lastName);
    }

    private static (string FirstName, string LastName) SplitDisplayName(string email)
    {
        var parts = email.Split('@', 2);
        var localPart = parts[0];
        var domainPart = parts.Length > 1 ? parts[1].Split('.')[0] : "user";

        return (Capitalize(localPart), Capitalize(domainPart));
    }

    private static string Capitalize(string value) =>
        string.IsNullOrEmpty(value) ? value : char.ToUpperInvariant(value[0]) + value[1..];
}
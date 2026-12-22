using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Resolves the authenticated eShopOnWeb user — identified by the JWT — into the identity
/// information the Maxio subscription service needs. The username is the stable key from which
/// Maxio customer/subscription references are derived, so the same user always converges on the
/// same Maxio records.
/// </summary>
internal static class SubscriptionUserResolver
{
    // IdentityUser carries no name fields, while Maxio requires a first/last name on every
    // customer; derive a deterministic, source-identifying pair from the account's email.
    private const string DerivedLastName = "eShopOnWeb";
    private const string FallbackFirstName = "eShop";

    public static async Task<SubscriptionSignupInfo?> ResolveAsync(UserManager<ApplicationUser> userManager, ClaimsPrincipal principal)
    {
        var userName = GetUserName(principal);
        if (string.IsNullOrWhiteSpace(userName))
        {
            return null;
        }

        var user = await userManager.FindByNameAsync(userName);
        if (user is null)
        {
            return null;
        }

        var userKey = user.UserName;
        var email = user.Email ?? userKey;
        if (string.IsNullOrWhiteSpace(userKey) || string.IsNullOrWhiteSpace(email))
        {
            // Identity requires a username; treat its absence as an unresolvable user.
            return null;
        }

        return new SubscriptionSignupInfo(
            UserName: userKey,
            Email: email,
            FirstName: DeriveFirstName(email),
            LastName: DerivedLastName);
    }

    private static string? GetUserName(ClaimsPrincipal principal)
    {
        // Covers both inbound claim-mapping outcomes (ClaimTypes.Name or the raw JWT claim).
        var name = principal.Identity?.Name;
        if (!string.IsNullOrWhiteSpace(name))
        {
            return name;
        }

        return principal.FindFirst(ClaimTypes.Name)?.Value
            ?? principal.FindFirst("unique_name")?.Value
            ?? principal.FindFirst("name")?.Value;
    }

    private static string DeriveFirstName(string? email)
    {
        if (string.IsNullOrWhiteSpace(email))
        {
            return FallbackFirstName;
        }

        var atIndex = email.IndexOf('@');
        var localPart = atIndex > 0 ? email.Substring(0, atIndex) : email;

        return string.IsNullOrWhiteSpace(localPart) ? FallbackFirstName : localPart;
    }
}
using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Resolves the eShopOnWeb identity user behind a JWT-authenticated PublicApi caller.
/// The PublicApi JWTs carry the account name (ClaimTypes.Name) but no name identifier,
/// so the user is looked up by name.
/// </summary>
internal static class CurrentUserResolver
{
    /// <summary>
    /// The authenticated eShopOnWeb user, with the data needed to key their Maxio customer.
    /// </summary>
    /// <param name="UserId">Identity user id — used as the Maxio customer reference.</param>
    /// <param name="UserName">Account/user name (the email address for eShopOnWeb accounts).</param>
    /// <param name="Email">Customer email address.</param>
    /// <param name="FirstName">Maxio requires a non-blank first name.</param>
    /// <param name="LastName">Maxio requires a non-blank last name.</param>
    public sealed record CurrentUser(string UserId, string UserName, string Email, string FirstName, string LastName);

    public static async Task<CurrentUser?> TryResolveAsync(UserManager<ApplicationUser> userManager, ClaimsPrincipal principal)
    {
        // The token is issued by IdentityTokenClaimService with ClaimTypes.Name; depending on
        // JWT claim-type mapping the principal may expose it under the long URI, "name", or
        // "unique_name", so all common forms are checked.
        var userName = principal.FindFirst(ClaimTypes.Name)?.Value
            ?? principal.FindFirst("name")?.Value
            ?? principal.FindFirst("unique_name")?.Value;

        if (string.IsNullOrWhiteSpace(userName))
        {
            return null;
        }

        var user = await userManager.FindByNameAsync(userName);
        if (user is null)
        {
            // Token is valid but the account no longer exists (e.g. in-memory store reset).
            return null;
        }

        var email = user.Email ?? user.UserName ?? userName;

        // eShopOnWeb accounts don't collect real names; Maxio customers require non-blank
        // first/last names, so both are derived from the account's email local-part.
        var localPart = email.Split('@')[0];

        return new CurrentUser(user.Id, user.UserName ?? userName, email, localPart, localPart);
    }
}
using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Turns the JWT caller into the <see cref="Subscriber"/> the billing provider knows. The caller's identity comes
/// only from the token's name claim (written by <c>IdentityTokenClaimService</c>), resolved to the Identity user.
/// </summary>
public static class SubscriberResolver
{
    /// <summary>Prefix of the Maxio customer reference: <c>eshop-user-{ApplicationUser.Id}</c>.</summary>
    public const string ReferencePrefix = "eshop-user-";

    /// <summary>Returns null when the token names no existing user.</summary>
    public static async Task<Subscriber?> ResolveAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> userManager)
    {
        var userName = principal.Identity?.IsAuthenticated == true ? principal.Identity.Name : null;
        if (string.IsNullOrWhiteSpace(userName))
        {
            return null;
        }

        var user = await userManager.FindByNameAsync(userName);
        if (user is null)
        {
            return null;
        }

        // The user id never changes for an account (a user name or email can), so it is the reference that
        // ties this user to exactly one Maxio customer.
        var email = string.IsNullOrWhiteSpace(user.Email) ? userName : user.Email;
        var localPart = email.Split('@', 2)[0];
        var firstName = string.IsNullOrWhiteSpace(localPart) ? userName : localPart;

        return new Subscriber(
            Reference: ReferencePrefix + user.Id,
            Email: email,
            FirstName: firstName,
            LastName: "eShopOnWeb");
    }
}

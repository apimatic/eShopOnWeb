using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Turns the authenticated JWT principal into the <see cref="BillingCustomer"/> the billing layer works with.
/// The identity always comes from the token (its name claim), confirmed against the identity store, never from the request.
/// </summary>
public sealed class BillingCallerResolver
{
    private readonly UserManager<ApplicationUser> _userManager;

    public BillingCallerResolver(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    public async Task<BillingCustomer> ResolveAsync(ClaimsPrincipal principal)
    {
        var userName = principal.Identity?.IsAuthenticated == true ? principal.Identity.Name : null;
        if (string.IsNullOrWhiteSpace(userName))
            throw new SubscriptionBillingException(401, "unauthenticated", "The bearer token does not identify a user.");

        var user = await _userManager.FindByNameAsync(userName);
        if (user is null || string.IsNullOrWhiteSpace(user.UserName))
            throw new SubscriptionBillingException(401, "unknown_user", "The bearer token's user no longer exists.");

        var email = string.IsNullOrWhiteSpace(user.Email) ? user.UserName : user.Email;

        // The Maxio customer reference is the normalized user name: unique per user in the identity store and stable
        // across restarts (the default in-memory identity store regenerates user ids on every start).
        var reference = (user.NormalizedUserName ?? user.UserName).Trim().ToLowerInvariant();

        // eShopOnWeb users carry no personal names, while Maxio requires first and last name: derive them from the email.
        var at = email.IndexOf('@');
        var firstName = at > 0 ? email[..at] : email;
        return new BillingCustomer(reference, email, firstName, "eShopOnWeb shopper");
    }
}

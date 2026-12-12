using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Turns the JWT caller into the billing <see cref="Subscriber"/>. The token carries only the user name, so the
/// user is looked up to get the canonical user name (the billing customer key, stable across restarts of the
/// in-memory identity store, and independent of the casing typed at login) and the email address.
/// </summary>
public class SubscriberResolver
{
    private readonly UserManager<ApplicationUser> _userManager;

    public SubscriberResolver(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    /// <returns>The subscriber, or null when the token does not identify a known user.</returns>
    public async Task<Subscriber?> ResolveAsync(ClaimsPrincipal principal)
    {
        var name = principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var user = await _userManager.FindByNameAsync(name);
        if (user?.UserName is not { Length: > 0 } userName)
        {
            return null;
        }

        var email = !string.IsNullOrWhiteSpace(user.Email) ? user.Email
            : userName.Contains('@') ? userName
            : null;

        if (email is null)
        {
            throw new BillingException(BillingErrorKind.InvalidRequest,
                "Your account has no email address; one is required for billing.");
        }

        return new Subscriber(userName, email);
    }
}

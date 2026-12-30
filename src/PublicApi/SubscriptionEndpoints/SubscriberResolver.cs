using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Turns the authenticated caller (JWT <see cref="ClaimTypes.Name"/>) into the <see cref="BillingCustomer"/> the billing
/// service acts for. The caller's identity only ever comes from the token, never from the request body.
/// </summary>
public class SubscriberResolver
{
    private readonly UserManager<ApplicationUser> _userManager;

    public SubscriberResolver(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    /// <returns>The billing customer, or null when the token names no existing user.</returns>
    public async Task<BillingCustomer?> ResolveAsync(ClaimsPrincipal principal)
    {
        var userName = principal.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrWhiteSpace(userName))
            return null;

        var user = await _userManager.FindByNameAsync(userName);
        if (user?.UserName is null)
            return null;

        // The billing customer's reference is the shopper's login name, lower-cased: it is what the token carries, it is
        // stable across database re-seeds (unlike the generated Identity user id), and eShopOnWeb offers no way to rename
        // an account. Maxio holds one customer per reference, which makes "ensure customer" idempotent.
        var reference = user.UserName.Trim().ToLowerInvariant();
        var email = string.IsNullOrWhiteSpace(user.Email) ? user.UserName : user.Email;
        return new BillingCustomer(reference, email, user.UserName);
    }
}

using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Resolves the authenticated shopper from the JWT. The token's name claim identifies the user; the identity store
/// supplies the canonical user name (so the billing customer does not depend on how the name was typed at login)
/// and the e-mail address.
/// </summary>
public class BillingCustomerResolver
{
    private readonly UserManager<ApplicationUser> _userManager;

    public BillingCustomerResolver(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    /// <returns>The shopper, or null when the token names no existing user.</returns>
    public virtual async Task<BillingCustomer?> ResolveAsync(ClaimsPrincipal principal)
    {
        var name = principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name))
            return null;

        var user = await _userManager.FindByNameAsync(name);
        if (user is null)
            return null;

        var userName = user.UserName ?? name;
        return new BillingCustomer(userName, user.Email ?? userName);
    }
}

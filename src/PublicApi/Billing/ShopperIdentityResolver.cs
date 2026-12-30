using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Maps the authenticated caller (JWT name claim = eShopOnWeb user name) to the billing customer. The Maxio
/// customer reference is the Identity user id: stable, unique, and never taken from the request.
/// </summary>
public sealed class ShopperIdentityResolver
{
    private const string DefaultLastName = "Shopper";
    private readonly UserManager<ApplicationUser> _userManager;

    public ShopperIdentityResolver(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    /// <returns>The billing customer, or null when the token does not name a known user.</returns>
    public async Task<BillingCustomer?> ResolveAsync(ClaimsPrincipal principal)
    {
        var userName = principal.Identity?.IsAuthenticated == true ? principal.Identity.Name : null;
        if (string.IsNullOrWhiteSpace(userName))
        {
            return null;
        }

        var user = await _userManager.FindByNameAsync(userName);
        if (user is null)
        {
            return null;
        }

        var email = !string.IsNullOrWhiteSpace(user.Email) ? user.Email! : user.UserName ?? userName;
        // Identity users carry no names, and Maxio requires non-blank first/last names.
        var localPart = email.Split('@')[0];
        var firstName = string.IsNullOrWhiteSpace(localPart) ? userName : localPart;

        return new BillingCustomer(user.Id, email, firstName, DefaultLastName);
    }
}

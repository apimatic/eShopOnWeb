using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Resolves the calling shopper from the JWT (its name claim is the eShopOnWeb user name).</summary>
public static class ShopperIdentity
{
    public static async Task<BillingShopper?> ResolveAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> userManager)
    {
        var userName = principal.Identity?.IsAuthenticated == true ? principal.Identity.Name : null;
        if (string.IsNullOrWhiteSpace(userName))
            return null;

        var user = await userManager.FindByNameAsync(userName);
        if (user?.UserName is null)
            return null;

        // The user name is the billing key: it is the identity's login and, unlike the row id, survives
        // the in-memory identity store being re-seeded on restart.
        var email = string.IsNullOrWhiteSpace(user.Email) ? user.UserName : user.Email;
        var at = email.IndexOf('@');
        var firstName = at > 0 ? email[..at] : user.UserName;

        // eShopOnWeb keeps no personal names; Maxio requires both, so the e-mail local part stands in
        // for the first name and the store name for the last.
        return new BillingShopper(user.UserName, email, firstName, "eShopOnWeb");
    }
}

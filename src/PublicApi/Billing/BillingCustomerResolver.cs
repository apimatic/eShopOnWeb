using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Maps the authenticated caller (from the JWT) to the <see cref="BillingCustomer"/> the billing system knows.
/// </summary>
public sealed class BillingCustomerResolver
{
    /// <summary>Namespaces eShopOnWeb's customer references on a Maxio site that may serve other apps.</summary>
    public const string ReferencePrefix = "eshop:";

    private readonly UserManager<ApplicationUser> _userManager;

    public BillingCustomerResolver(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    /// <summary>Returns null when the token does not identify an existing eShopOnWeb user.</summary>
    public async Task<BillingCustomer?> ResolveAsync(ClaimsPrincipal principal)
    {
        var userName = principal.Identity?.IsAuthenticated == true ? principal.Identity.Name : null;
        if (string.IsNullOrWhiteSpace(userName))
        {
            return null;
        }

        var user = await _userManager.FindByNameAsync(userName);
        if (user?.UserName is null)
        {
            return null;
        }

        // The user name is eShopOnWeb's shopper identity (it is the buyer id on baskets and orders), so it is
        // the billing reference too. Lower-cased so the reference never varies with the casing of a login.
        var reference = ReferencePrefix + user.UserName.Trim().ToLowerInvariant();
        var email = string.IsNullOrWhiteSpace(user.Email) ? user.UserName : user.Email;

        // Identity users carry no name fields; Maxio requires both, so derive them from the e-mail.
        var at = email.IndexOf('@');
        var firstName = at > 0 ? email[..at] : email;

        return new BillingCustomer(reference, email, firstName, "Shopper");
    }
}

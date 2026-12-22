using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Resolves the authenticated shopper (from the JWT bearer identity) into a
/// <see cref="ShopperIdentity"/> for the Maxio billing integration. The PublicApi JWT
/// carries only the user name, so the account record is loaded to obtain the e-mail
/// address used for the Maxio customer.
/// </summary>
public static class ShopperIdentityResolver
{
    public static async Task<ShopperIdentity?> ResolveAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> userManager)
    {
        if (principal?.Identity?.IsAuthenticated != true)
        {
            return null;
        }

        // ClaimTypes.Name is mapped by the JWT handler; check the raw JWT claim as well.
        var userName = principal.FindFirst(ClaimTypes.Name)?.Value
                       ?? principal.FindFirst("unique_name")?.Value;

        if (string.IsNullOrWhiteSpace(userName))
        {
            return null;
        }

        var user = await userManager.FindByNameAsync(userName);
        if (user is null)
        {
            return null;
        }

        var email = !string.IsNullOrWhiteSpace(user.Email) ? user.Email! : userName;
        var (firstName, lastName) = DeriveName(email);

        return new ShopperIdentity(user.Id, userName, email, firstName, lastName);
    }

    /// <summary>
    /// Derives a first/last name from the e-mail local part (e.g. "jane.doe@contoso.com"
    /// → Jane Doe). Maxio customers require both names.
    /// </summary>
    private static (string FirstName, string LastName) DeriveName(string email)
    {
        var localPart = email.Split('@')[0];
        var separators = new[] { '.', '_', '-', '+' };
        var parts = localPart.Split(separators, StringSplitOptions.RemoveEmptyEntries);

        var firstName = Capitalize(parts.Length > 0 ? parts[0] : "Web");
        var lastName = Capitalize(parts.Length > 1 ? parts[1] : "Shopper");
        return (firstName, lastName);
    }

    private static string Capitalize(string value) =>
        string.IsNullOrEmpty(value)
            ? value
            : char.ToUpperInvariant(value[0]) + value.Substring(1);
}
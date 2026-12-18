using System;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionIdentity
{
    public static async Task<UserBillingProfile?> ResolveAsync(
        ClaimsPrincipal principal,
        UserManager<ApplicationUser> userManager)
    {
        var userName = principal.Identity?.Name
            ?? principal.FindFirstValue(ClaimTypes.Name)
            ?? principal.FindFirstValue(ClaimTypes.Email)
            ?? principal.FindFirstValue("sub");

        if (string.IsNullOrWhiteSpace(userName))
        {
            return null;
        }

        var user = await userManager.FindByNameAsync(userName);
        if (user is null)
        {
            user = await userManager.FindByEmailAsync(userName);
        }

        var reference = NormalizeReference(userName);
        var email = user?.Email ?? user?.UserName ?? principal.FindFirstValue(ClaimTypes.Email) ?? userName;
        var (firstName, lastName) = DeriveNames(email, userName);

        return new UserBillingProfile
        {
            UserReference = reference,
            Email = email,
            FirstName = firstName,
            LastName = lastName
        };
    }

    private static string NormalizeReference(string userName)
    {
        return userName.Trim().ToLowerInvariant();
    }

    private static (string FirstName, string LastName) DeriveNames(string email, string userName)
    {
        var source = string.IsNullOrWhiteSpace(email) ? userName : email;
        var localPart = source.Split('@')[0];
        var tokens = localPart.Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries);

        var firstName = tokens.Length > 0 ? tokens[0] : localPart;
        var lastName = tokens.Length > 1 ? tokens[^1] : "Shopper";

        if (string.IsNullOrWhiteSpace(firstName))
        {
            firstName = "eShop";
        }

        if (string.IsNullOrWhiteSpace(lastName))
        {
            lastName = "Shopper";
        }

        return (firstName, lastName);
    }
}

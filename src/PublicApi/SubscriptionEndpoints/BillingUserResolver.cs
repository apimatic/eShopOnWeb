using System;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class BillingUserResolver
{
    public static async Task<BillingCustomerIdentity?> ResolveAsync(
        ClaimsPrincipal? principal,
        UserManager<ApplicationUser> userManager)
    {
        var userName = principal?.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            return null;
        }

        var appUser = await userManager.FindByNameAsync(userName);
        if (appUser is null)
        {
            return null;
        }

        var email = !string.IsNullOrWhiteSpace(appUser.Email) ? appUser.Email! : userName;
        var reference = $"eshopweb:{userName.Trim().ToLowerInvariant()}";
        var (firstName, lastName) = DeriveName(email);

        return new BillingCustomerIdentity(
            appUser.Id,
            reference,
            email,
            firstName,
            lastName);
    }

    private static (string FirstName, string LastName) DeriveName(string email)
    {
        var localPart = email.Split('@', 2)[0];
        var tokens = localPart
            .Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(token => char.ToUpperInvariant(token[0]) + token[1..])
            .ToList();

        if (tokens.Count == 0)
        {
            return ("eShop", "Customer");
        }

        if (tokens.Count == 1)
        {
            return (tokens[0], "Customer");
        }

        return (tokens[0], string.Join(" ", tokens.Skip(1)));
    }
}



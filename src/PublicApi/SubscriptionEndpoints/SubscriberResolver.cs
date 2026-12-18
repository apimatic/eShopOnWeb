using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriberResolver
{
    public static async Task<SubscriberProfile> ResolveAsync(ClaimsPrincipal? principal, UserManager<ApplicationUser> userManager)
    {
        var userName = principal?.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new BillingRequestException(401, "Authenticated user identity is missing.");
        }

        var user = await userManager.FindByNameAsync(userName);
        if (user is null)
        {
            throw new BillingRequestException(401, "Authenticated user was not found.");
        }

        var email = !string.IsNullOrWhiteSpace(user.Email) ? user.Email : user.UserName ?? userName;
        var (firstName, lastName) = DeriveName(email);

        return new SubscriberProfile(
            user.Id,
            user.UserName ?? userName,
            email,
            firstName,
            lastName);
    }

    private static (string FirstName, string LastName) DeriveName(string email)
    {
        var localPart = email.Split('@')[0];
        var parts = localPart.Split(new[] { '.', '_', '-' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2)
        {
            return (Capitalize(parts[0]), Capitalize(parts[1]));
        }

        var first = string.IsNullOrWhiteSpace(localPart) ? "eShop" : Capitalize(localPart);
        return (first, "Customer");
    }

    private static string Capitalize(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return value;
        }

        return char.ToUpperInvariant(value[0]) + value.Substring(1);
    }
}

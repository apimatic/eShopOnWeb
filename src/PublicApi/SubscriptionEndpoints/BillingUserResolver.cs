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
    public static async Task<BillingUser> ResolveAsync(
        ClaimsPrincipal principal,
        UserManager<ApplicationUser> userManager)
    {
        var userName = principal.Identity?.Name
            ?? principal.FindFirstValue(ClaimTypes.Name)
            ?? principal.FindFirstValue("unique_name")
            ?? principal.FindFirstValue("sub");

        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new InvalidOperationException(
                "The authenticated principal does not contain a user name claim.");
        }

        userName = userName.Trim();

        var applicationUser = await userManager.FindByNameAsync(userName);
        if (applicationUser is null && userName.Contains('@'))
        {
            applicationUser = await userManager.FindByEmailAsync(userName);
        }

        var email = !string.IsNullOrWhiteSpace(applicationUser?.Email)
            ? applicationUser!.Email!
            : userName;

        var (firstName, lastName) = SplitName(email, userName);

        return new BillingUser(
            Reference: userName,
            Email: email,
            FirstName: firstName,
            LastName: lastName);
    }

    private static (string FirstName, string LastName) SplitName(string email, string userName)
    {
        var source = !string.IsNullOrWhiteSpace(email) ? email : userName;
        var atIndex = source.IndexOf('@');
        var localPart = atIndex > 0 ? source[..atIndex] : source;

        var parts = localPart
            .Split(new[] { '.', '_', '-', ' ' }, StringSplitOptions.RemoveEmptyEntries);

        if (parts.Length == 0)
        {
            return ("eShop", "Customer");
        }

        var firstName = parts[0];
        var lastName = parts.Length > 1 ? parts[^1] : "Customer";

        return (firstName, lastName);
    }
}

using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Resolves the billing identity from the JWT; the caller is never taken from the request body.</summary>
public static class SubscriptionIdentity
{
    public static async Task<BillingUser> ResolveAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> users,
        string? firstName, string? lastName)
    {
        var name = principal.Identity?.Name;
        var user = string.IsNullOrEmpty(name) ? null : await users.FindByNameAsync(name);
        if (user is null)
        {
            throw new MaxioException(401, "Unknown user.");
        }

        var email = user.Email ?? user.UserName ?? name!;
        var local = email.Split('@')[0];
        return new BillingUser(user.Id, email,
            string.IsNullOrWhiteSpace(firstName) ? local : firstName.Trim(),
            string.IsNullOrWhiteSpace(lastName) ? "Customer" : lastName.Trim());
    }
}

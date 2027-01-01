using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Derives the billing customer from the validated JWT only; nothing identity-related is taken from a body or route.</summary>
public static class SubscriptionCaller
{
    public static async Task<BillingCustomer?> ResolveAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> userManager)
    {
        var name = principal.FindFirstValue(ClaimTypes.Name) ?? principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var user = await userManager.FindByNameAsync(name);
        if (user is null)
        {
            return null;
        }

        var email = string.IsNullOrWhiteSpace(user.Email) ? user.UserName! : user.Email!;
        var local = email.Split('@')[0];
        var parts = local.Split(new[] { '.', '_', '-', '+' }, System.StringSplitOptions.RemoveEmptyEntries);
        var first = parts.Length > 0 ? Capitalize(parts[0]) : "Customer";
        var last = parts.Length > 1 ? Capitalize(string.Join(' ', parts[1..])) : "Shopper";
        return new BillingCustomer($"eshopweb-user:{user.Id}", email, first, last);
    }

    private static string Capitalize(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
}

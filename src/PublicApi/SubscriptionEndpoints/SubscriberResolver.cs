using System.Linq;
using System.Security.Claims;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Turns the caller's token into the identity billing knows them by.
/// </summary>
public static class SubscriberResolver
{
    public static async Task<Subscriber?> ResolveAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> userManager)
    {
        var userName = principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName)) return null;

        var user = await userManager.FindByNameAsync(userName);
        if (user?.UserName == null) return null;

        var email = string.IsNullOrWhiteSpace(user.Email) ? user.UserName : user.Email;

        // ApplicationUser holds no personal name, so derive one from the email address.
        var parts = Regex.Split(email.Split('@')[0], "[._+-]+")
            .Where(p => p.Length > 0)
            .Select(p => char.ToUpperInvariant(p[0]) + p[1..])
            .ToArray();

        return new Subscriber(
            CustomerReferenceFor(user.UserName),
            email,
            parts.Length > 0 ? parts[0] : "eShopOnWeb",
            parts.Length > 1 ? string.Join(" ", parts.Skip(1)) : "Shopper");
    }

    /// <summary>
    /// The user name, not the database id: it cannot be changed in eShopOnWeb, and unlike the id it
    /// survives a re-seed (every restart with the in-memory database).
    /// </summary>
    public static string CustomerReferenceFor(string userName) => userName.Trim().ToLowerInvariant();
}

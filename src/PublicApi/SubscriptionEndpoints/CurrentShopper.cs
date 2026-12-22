using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// The authenticated eShopOnWeb shopper, resolved from the JWT caller identity.
/// The user id is used as the stable reference for the shopper's Maxio customer.
/// </summary>
public class CurrentShopper
{
    public CurrentShopper(string id, string userName, string? email)
    {
        Id = id;
        UserName = userName;
        Email = email;
    }

    public string Id { get; }

    public string UserName { get; }

    public string? Email { get; }

    /// <summary>
    /// Resolves the shopper from the authenticated principal's name claim.
    /// Returns null when the token carries no name or the account no longer exists
    /// (e.g. an in-memory identity store was restarted under a live token).
    /// </summary>
    public static async Task<CurrentShopper?> ResolveAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> userManager)
    {
        var userName = principal.FindFirst(ClaimTypes.Name)?.Value
            ?? principal.FindFirst("unique_name")?.Value
            ?? principal.FindFirst("name")?.Value
            ?? principal.Identity?.Name;

        if (string.IsNullOrWhiteSpace(userName))
        {
            return null;
        }

        var user = await userManager.FindByNameAsync(userName);
        if (user is null)
        {
            return null;
        }

        return new CurrentShopper(user.Id, user.UserName ?? userName, user.Email);
    }
}
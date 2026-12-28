using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class ShopperResolver
{
    /// <summary>Identity comes only from the validated token; null means the token carries none.</summary>
    public static string? ReferenceOf(ClaimsPrincipal user) => user.FindFirstValue(ClaimTypes.Name);

    public static async Task<ShopperIdentity?> ResolveAsync(ClaimsPrincipal user, UserManager<ApplicationUser>? users = null)
    {
        var reference = ReferenceOf(user);
        if (string.IsNullOrWhiteSpace(reference)) return null;
        string? email = null;
        if (users is not null)
            email = (await users.FindByNameAsync(reference))?.Email;
        return new ShopperIdentity(reference, email);
    }
}

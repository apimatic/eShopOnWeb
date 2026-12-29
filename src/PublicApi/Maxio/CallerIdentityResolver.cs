using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>Builds the Maxio customer identity from the JWT (the token carries only the user name).</summary>
public class CallerIdentityResolver
{
    private readonly UserManager<ApplicationUser> _userManager;

    public CallerIdentityResolver(UserManager<ApplicationUser> userManager) => _userManager = userManager;

    public async Task<CallerIdentity?> ResolveAsync(ClaimsPrincipal principal)
    {
        var name = principal.FindFirstValue(ClaimTypes.Name)?.Trim();
        if (string.IsNullOrEmpty(name)) return null;

        var user = await _userManager.FindByNameAsync(name);
        var email = string.IsNullOrWhiteSpace(user?.Email) ? name : user!.Email!;
        var local = email.Split('@')[0];
        var parts = local.Split(new[] { '.', '_', '-', ' ' }, System.StringSplitOptions.RemoveEmptyEntries);
        var first = Capitalize(parts.Length > 0 ? parts[0] : local);
        var last = parts.Length > 1 ? Capitalize(parts[^1]) : "Shopper";
        return new CallerIdentity(name.ToLowerInvariant(), email, first, last);
    }

    private static string Capitalize(string s) => s.Length == 0 ? "Shopper" : char.ToUpperInvariant(s[0]) + s[1..];
}

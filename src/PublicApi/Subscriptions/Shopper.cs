using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>The eShopOnWeb user as the billing layer needs to know them.</summary>
public sealed record Shopper(string UserId, string Email, string FirstName, string LastName)
{
    /// <summary>Stable key mapping the eShop user to the Maxio customer (looked up by reference, no extra database).</summary>
    public string Reference => $"eshop-user:{UserId}";
}

public interface IShopperDirectory
{
    Task<Shopper?> FindByUserNameAsync(string? userName, CancellationToken ct);
}

public sealed class IdentityShopperDirectory : IShopperDirectory
{
    private readonly UserManager<ApplicationUser> _userManager;

    public IdentityShopperDirectory(UserManager<ApplicationUser> userManager) => _userManager = userManager;

    public async Task<Shopper?> FindByUserNameAsync(string? userName, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(userName)) return null;
        var user = await _userManager.FindByNameAsync(userName);
        if (user is null) return null;

        var email = user.Email ?? user.UserName ?? userName;
        var local = email.Split('@')[0];
        var parts = local.Split(new[] { '.', '_', '-', '+' }, System.StringSplitOptions.RemoveEmptyEntries);
        var first = parts.Length > 0 ? Capitalize(parts[0]) : "Shopper";
        var last = parts.Length > 1 ? Capitalize(string.Join(' ', parts.Skip(1))) : "Customer";
        return new Shopper(user.Id, email, first, last);
    }

    private static string Capitalize(string s) =>
        s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
}

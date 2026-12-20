using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>The identity information needed to map a JWT caller to a Maxio customer.</summary>
public sealed record ShopperIdentity(string UserId, string Email);

public interface IShopperResolver
{
    Task<ShopperIdentity> ResolveAsync(ClaimsPrincipal principal, CancellationToken cancellationToken);
}

/// <summary>
/// Resolves the authenticated JWT name claim to the local user. The user id (not the
/// email) is used as the Maxio customer reference so renames do not orphan billing data.
/// </summary>
public sealed class ShopperResolver : IShopperResolver
{
    private readonly UserManager<ApplicationUser> _userManager;

    public ShopperResolver(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    public async Task<ShopperIdentity> ResolveAsync(ClaimsPrincipal principal, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var userName = principal.FindFirst(ClaimTypes.Name)?.Value;
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new UnauthorizedAccessException("The bearer token does not identify a shopper.");
        }

        var user = await _userManager.FindByNameAsync(userName);
        if (user is null)
        {
            throw new UnauthorizedAccessException("The shopper in the bearer token no longer exists.");
        }

        return new ShopperIdentity(user.Id, user.Email ?? userName);
    }
}

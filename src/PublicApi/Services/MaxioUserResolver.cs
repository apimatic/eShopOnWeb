using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Services;

public sealed record MaxioUserProfile(string UserId, string UserName, string Email);

public sealed class MaxioUserResolver
{
    private readonly UserManager<ApplicationUser> _userManager;

    public MaxioUserResolver(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    public async Task<MaxioUserProfile> ResolveAsync(ClaimsPrincipal principal, CancellationToken cancellationToken)
    {
        var name = principal.Identity?.Name
            ?? principal.FindFirstValue(ClaimTypes.Name)
            ?? principal.FindFirstValue("unique_name")
            ?? principal.FindFirstValue("sub")
            ?? principal.FindFirstValue(ClaimTypes.NameIdentifier);

        if (string.IsNullOrWhiteSpace(name))
        {
            throw new MaxioUnauthorizedException("The authenticated token does not contain a user identity.");
        }

        var user = await _userManager.FindByNameAsync(name)
            ?? await _userManager.FindByEmailAsync(name);

        if (user is null)
        {
            throw new MaxioUnauthorizedException("The authenticated user was not found.");
        }

        return new MaxioUserProfile(
            user.Id,
            user.UserName ?? name,
            user.Email ?? user.UserName ?? name);
    }
}

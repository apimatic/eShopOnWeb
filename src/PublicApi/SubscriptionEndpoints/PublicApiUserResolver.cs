using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class PublicApiUserResolver
{
    private readonly UserManager<ApplicationUser> _userManager;

    public PublicApiUserResolver(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    public Task<ApplicationUser?> ResolveAsync(ClaimsPrincipal principal)
    {
        var username = principal.Identity?.Name ?? principal.FindFirstValue(ClaimTypes.Name);
        return string.IsNullOrWhiteSpace(username)
            ? Task.FromResult<ApplicationUser?>(null)
            : _userManager.FindByNameAsync(username);
    }
}

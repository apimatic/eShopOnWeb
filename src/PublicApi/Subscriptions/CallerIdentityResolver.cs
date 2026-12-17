using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public interface ICallerIdentityResolver
{
    Task<CallerIdentity?> ResolveAsync(ClaimsPrincipal principal, CancellationToken cancellationToken);
}

public sealed class CallerIdentityResolver : ICallerIdentityResolver
{
    private readonly UserManager<ApplicationUser> _userManager;

    public CallerIdentityResolver(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    public async Task<CallerIdentity?> ResolveAsync(ClaimsPrincipal principal, CancellationToken cancellationToken)
    {
        var username = principal.Identity?.Name
            ?? principal.FindFirstValue(ClaimTypes.Name)
            ?? principal.FindFirstValue("unique_name");

        if (string.IsNullOrWhiteSpace(username))
        {
            return null;
        }

        var user = await _userManager.FindByNameAsync(username);
        var email = user?.Email ?? principal.FindFirstValue(ClaimTypes.Email);
        return CallerIdentity.Create(username, email);
    }
}

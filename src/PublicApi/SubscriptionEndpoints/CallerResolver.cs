using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Turns the validated JWT identity into the stable user id used as the Maxio customer reference.</summary>
public class CallerResolver
{
    private readonly UserManager<ApplicationUser> _userManager;

    public CallerResolver(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    public async Task<Caller> ResolveAsync(ClaimsPrincipal principal)
    {
        var userName = principal.Identity?.Name ?? principal.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrEmpty(userName))
            throw new BillingException(401, "Not authenticated.");

        var user = await _userManager.FindByNameAsync(userName);
        if (user is null)
            throw new BillingException(401, "Unknown user.");

        return new Caller(user.Id, user.UserName ?? userName, user.Email);
    }
}

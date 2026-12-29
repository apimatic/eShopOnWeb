using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public interface ISubscriberResolver
{
    /// <summary>Resolves the token's identity to a stored user, or null.</summary>
    Task<Subscriber?> ResolveAsync(ClaimsPrincipal principal);
}

/// <summary>
/// The JWT issued by this API carries only the user name (and roles), so the immutable Identity user id,
/// used as the Maxio customer reference, is looked up server-side. The caller never supplies it.
/// </summary>
public class IdentitySubscriberResolver : ISubscriberResolver
{
    private readonly UserManager<ApplicationUser> _userManager;

    public IdentitySubscriberResolver(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    public async Task<Subscriber?> ResolveAsync(ClaimsPrincipal principal)
    {
        var name = principal.Identity?.Name ?? principal.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrWhiteSpace(name))
            return null;

        var user = await _userManager.FindByNameAsync(name);
        if (user is null)
            return null;

        var email = user.Email ?? user.UserName ?? name;
        return new Subscriber(user.Id, email, user.UserName);
    }
}

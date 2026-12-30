using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public interface ISubscriberResolver
{
    /// <summary>Resolves the eShopOnWeb user behind the JWT. Null when the token names no known user.</summary>
    Task<SubscriberIdentity?> ResolveAsync(ClaimsPrincipal principal);
}

public class SubscriberResolver : ISubscriberResolver
{
    private readonly UserManager<ApplicationUser> _users;
    public SubscriberResolver(UserManager<ApplicationUser> users) => _users = users;

    public async Task<SubscriberIdentity?> ResolveAsync(ClaimsPrincipal principal)
    {
        var name = principal.Identity?.Name
                   ?? principal.FindFirst(ClaimTypes.Name)?.Value
                   ?? principal.FindFirst("unique_name")?.Value
                   ?? principal.FindFirst("name")?.Value;
        if (string.IsNullOrWhiteSpace(name)) return null;
        var user = await _users.FindByNameAsync(name);
        if (user is null) return null;
        return new SubscriberIdentity(user.Id, user.Email ?? user.UserName ?? name);
    }
}

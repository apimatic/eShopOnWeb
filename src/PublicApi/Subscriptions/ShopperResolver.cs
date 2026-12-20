using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Resolves the JWT's user name claim to the eShopOnWeb user. The JWT issued by this API
/// contains ClaimTypes.Name (and roles), not a NameIdentifier claim, so lookup by name
/// is deliberate.
/// </summary>
public sealed class ShopperResolver
{
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public ShopperResolver(UserManager<ApplicationUser> userManager, IHttpContextAccessor httpContextAccessor)
    {
        _userManager = userManager;
        _httpContextAccessor = httpContextAccessor;
    }

    /// <summary>The current request's cancellation token, for endpoints with a fixed signature.</summary>
    public CancellationToken RequestAborted => _httpContextAccessor.HttpContext?.RequestAborted ?? CancellationToken.None;

    public Task<ShopperIdentity?> ResolveAsync() => ResolveAsync(_httpContextAccessor.HttpContext?.User ?? new ClaimsPrincipal());

    public async Task<ShopperIdentity?> ResolveAsync(ClaimsPrincipal principal)
    {
        var userName = principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName)) return null;

        var user = await _userManager.FindByNameAsync(userName);
        if (user is null) return null;

        var email = string.IsNullOrWhiteSpace(user.Email) ? userName : user.Email;
        var first = email.Split('@')[0];
        if (string.IsNullOrWhiteSpace(first)) first = "eShopOnWeb";

        return new ShopperIdentity(user.Id, email, first, "eShopOnWeb");
    }
}

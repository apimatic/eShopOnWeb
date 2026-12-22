using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Resolves the authenticated shopper (from the JWT bearer identity of the current
/// request) for the subscription billing endpoints.
/// </summary>
public interface ICurrentShopperAccessor
{
    Task<ShopperIdentity?> GetAsync(CancellationToken cancellationToken = default);
}

public sealed class CurrentShopperAccessor : ICurrentShopperAccessor
{
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly UserManager<ApplicationUser> _userManager;

    public CurrentShopperAccessor(IHttpContextAccessor httpContextAccessor, UserManager<ApplicationUser> userManager)
    {
        _httpContextAccessor = httpContextAccessor;
        _userManager = userManager;
    }

    public Task<ShopperIdentity?> GetAsync(CancellationToken cancellationToken = default)
    {
        var httpContext = _httpContextAccessor.HttpContext;
        return httpContext is null
            ? Task.FromResult<ShopperIdentity?>(null)
            : ShopperIdentityResolver.ResolveAsync(httpContext.User, _userManager);
    }
}
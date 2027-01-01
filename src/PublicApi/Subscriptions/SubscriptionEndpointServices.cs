using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscriptionEndpointServices
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public SubscriptionEndpointServices(
        IHttpContextAccessor httpContextAccessor,
        UserManager<ApplicationUser> userManager,
        MaxioSubscriptionService subscriptionService)
    {
        _httpContextAccessor = httpContextAccessor;
        UserManager = userManager;
        SubscriptionService = subscriptionService;
    }

    public UserManager<ApplicationUser> UserManager { get; }
    public MaxioSubscriptionService SubscriptionService { get; }
    public ClaimsPrincipal User => _httpContextAccessor.HttpContext?.User ?? new ClaimsPrincipal();
    public CancellationToken CancellationToken => _httpContextAccessor.HttpContext?.RequestAborted ?? CancellationToken.None;
}

using System.Threading;
using System.Threading.Tasks;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionEndpointServices
{
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public SubscriptionEndpointServices(
        UserManager<ApplicationUser> userManager,
        IMaxioSubscriptionService subscriptionService,
        IHttpContextAccessor httpContextAccessor)
    {
        _userManager = userManager;
        SubscriptionService = subscriptionService;
        _httpContextAccessor = httpContextAccessor;
    }

    public IMaxioSubscriptionService SubscriptionService { get; }
    public ClaimsPrincipal? User => _httpContextAccessor.HttpContext?.User;
    public CancellationToken RequestAborted => _httpContextAccessor.HttpContext?.RequestAborted ?? CancellationToken.None;

    public async Task<ApplicationUser?> ResolveCurrentUserAsync()
    {
        var userName = User?.Identity?.Name;
        return string.IsNullOrWhiteSpace(userName)
            ? null
            : await _userManager.FindByNameAsync(userName);
    }
}

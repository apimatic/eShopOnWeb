using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public interface ICurrentEshopUser
{
    Task<ApplicationUser> GetAsync(CancellationToken cancellationToken);
}

public sealed class CurrentEshopUser : ICurrentEshopUser
{
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly UserManager<ApplicationUser> _userManager;

    public CurrentEshopUser(
        IHttpContextAccessor httpContextAccessor,
        UserManager<ApplicationUser> userManager)
    {
        _httpContextAccessor = httpContextAccessor;
        _userManager = userManager;
    }

    public async Task<ApplicationUser> GetAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ClaimsPrincipal? principal = _httpContextAccessor.HttpContext?.User;
        string? username = principal?.Identity?.Name;
        if (string.IsNullOrWhiteSpace(username))
        {
            throw new SubscriptionBillingException(System.Net.HttpStatusCode.Unauthorized,
                "The authenticated account could not be resolved.");
        }

        var user = await _userManager.FindByNameAsync(username);
        if (user is null)
        {
            throw new SubscriptionBillingException(System.Net.HttpStatusCode.Unauthorized,
                "The authenticated account could not be resolved.");
        }

        return user;
    }
}

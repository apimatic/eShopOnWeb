using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>The shopper named by the bearer token of the current request.</summary>
public class CurrentSubscriber
{
    private readonly IHttpContextAccessor _httpContext;
    private readonly UserManager<ApplicationUser> _userManager;

    public CurrentSubscriber(IHttpContextAccessor httpContext, UserManager<ApplicationUser> userManager)
    {
        _httpContext = httpContext;
        _userManager = userManager;
    }

    public CancellationToken RequestAborted => _httpContext.HttpContext?.RequestAborted ?? CancellationToken.None;

    /// <returns>Null when the token names no existing user.</returns>
    public async Task<Subscriber?> GetAsync()
    {
        var userName = _httpContext.HttpContext?.User.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            return null;
        }

        var user = await _userManager.FindByNameAsync(userName);
        if (user?.UserName is null)
        {
            return null;
        }

        return new Subscriber(user.UserName, string.IsNullOrWhiteSpace(user.Email) ? user.UserName : user.Email);
    }
}

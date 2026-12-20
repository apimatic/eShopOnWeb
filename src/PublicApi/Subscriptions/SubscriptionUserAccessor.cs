using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class SubscriptionUserAccessor : ISubscriptionUserAccessor
{
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly UserManager<ApplicationUser> _userManager;

    public SubscriptionUserAccessor(IHttpContextAccessor httpContextAccessor, UserManager<ApplicationUser> userManager)
    {
        _httpContextAccessor = httpContextAccessor;
        _userManager = userManager;
    }

    public async Task<SubscriptionUserContext> GetCurrentUserAsync(CancellationToken cancellationToken = default)
    {
        var principal = _httpContextAccessor.HttpContext?.User;
        if (principal is null || principal.Identity?.IsAuthenticated != true)
        {
            throw new BillingUnauthorizedException("A valid bearer token is required.");
        }

        // This app's JWT contains the username (emitted as "unique_name"), not a
        // NameIdentifier claim, so resolve the Identity user by username.
        var userName = principal.FindFirst(ClaimTypes.Name)?.Value
            ?? principal.FindFirst("unique_name")?.Value
            ?? principal.FindFirst("name")?.Value
            ?? principal.Identity?.Name;

        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new BillingUnauthorizedException("The bearer token does not contain a user name.");
        }

        var user = await _userManager.FindByNameAsync(userName);
        if (user is null)
        {
            throw new BillingUnauthorizedException("The authenticated user could not be resolved.");
        }

        var email = user.Email ?? user.UserName ?? string.Empty;
        return new SubscriptionUserContext(user.Id, email, email);
    }
}

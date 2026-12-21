using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Resolves the caller from the validated JWT. The token issued by this API uses
/// ClaimTypes.Name (the username); the stable application user id is looked up in
/// Identity so the Maxio customer reference survives username/email changes.
/// </summary>
internal sealed class SubscriptionUserAccessor : ISubscriptionUserAccessor
{
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly UserManager<ApplicationUser> _userManager;

    public SubscriptionUserAccessor(IHttpContextAccessor httpContextAccessor, UserManager<ApplicationUser> userManager)
    {
        _httpContextAccessor = httpContextAccessor;
        _userManager = userManager;
    }

    public async Task<SubscriptionUser> GetCurrentUserAsync(CancellationToken cancellationToken)
    {
        var user = _httpContextAccessor.HttpContext?.User;
        if (user?.Identity?.IsAuthenticated != true)
        {
            throw new UnauthorizedAccessException("A bearer token is required to manage subscriptions.");
        }

        var userName = user.FindFirstValue(ClaimTypes.Name)
                       ?? user.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new UnauthorizedAccessException("The bearer token does not identify a user.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        var applicationUser = await _userManager.FindByNameAsync(userName);

        // Identity user ids are GUIDs. Falling back to the token subject keeps
        // locally-issued tokens (e.g. in tests) usable without an Identity row.
        var id = applicationUser?.Id ?? user.FindFirstValue(ClaimTypes.NameIdentifier) ?? userName;
        var email = applicationUser?.Email ?? userName;
        return new SubscriptionUser(id, email, userName);
    }
}

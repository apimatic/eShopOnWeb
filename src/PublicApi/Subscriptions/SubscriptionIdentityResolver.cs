using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record SubscriptionIdentity(string UserKey, string Email);

public interface ISubscriptionIdentityResolver
{
    /// <summary>
    /// A stable, provider-side-safe key derived from the authenticated eShopOnWeb user id
    /// (the JWT carries the username, never a sub claim), plus the contact email to give Maxio.
    /// </summary>
    Task<SubscriptionIdentity> ResolveAsync(ClaimsPrincipal principal, CancellationToken ct);
}

public sealed class SubscriptionIdentityResolver : ISubscriptionIdentityResolver
{
    private const string ReferencePrefix = "eshop-user:";
    private readonly UserManager<ApplicationUser> _userManager;

    public SubscriptionIdentityResolver(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    public async Task<SubscriptionIdentity> ResolveAsync(ClaimsPrincipal principal, CancellationToken ct)
    {
        var userName = principal.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new Maxio.MaxioServiceException("A valid bearer token is required.", callerError: true);
        }

        var user = await _userManager.FindByNameAsync(userName);
        if (user is null)
        {
            throw new Maxio.MaxioServiceException("The authenticated user could not be resolved.", callerError: true);
        }

        var email = string.IsNullOrWhiteSpace(user.Email) ? userName : user.Email;
        return new SubscriptionIdentity(ReferencePrefix + user.Id, email);
    }
}

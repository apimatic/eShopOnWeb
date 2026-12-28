using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>Turns the JWT principal into the stable identity the billing integration keys on.</summary>
public class CallerResolver
{
    private readonly UserManager<ApplicationUser> _users;

    public CallerResolver(UserManager<ApplicationUser> users) => _users = users;

    public async Task<Caller> ResolveAsync(ClaimsPrincipal principal)
    {
        var name = principal.FindFirstValue(ClaimTypes.Name) ?? principal.Identity?.Name;
        var user = string.IsNullOrEmpty(name) ? null : await _users.FindByNameAsync(name);
        if (user is null)
            throw new SubscriptionException(SubscriptionFailure.NotFound, "User not found.");

        var email = user.Email ?? user.UserName ?? name!;
        var local = email.Split('@')[0];
        return new Caller(user.Id, email, string.IsNullOrWhiteSpace(local) ? "Shopper" : local, "eShopOnWeb");
    }
}

using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public interface ICallerResolver
{
    Task<Caller> ResolveAsync(ClaimsPrincipal user);
}

/// <summary>
/// Builds the Maxio customer identity from the JWT. The token only carries the username
/// (ClaimTypes.Name); the email comes from the identity store.
/// </summary>
public class CallerResolver : ICallerResolver
{
    private readonly UserManager<ApplicationUser> _userManager;

    public CallerResolver(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    public async Task<Caller> ResolveAsync(ClaimsPrincipal user)
    {
        var name = user.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrWhiteSpace(name))
            throw new SubscriptionException(401, "Token carries no user name.");

        var appUser = await _userManager.FindByNameAsync(name);
        if (appUser is null)
            throw new SubscriptionException(401, "Unknown user.");

        var email = !string.IsNullOrWhiteSpace(appUser.Email) ? appUser.Email! : name;
        var local = email.Contains('@') ? email[..email.IndexOf('@')] : email;
        // Stable, deterministic reference: one Maxio customer per eShopOnWeb user name.
        var reference = "eshop-user:" + name.Trim().ToLowerInvariant();
        // The identity store has no first/last name; derive a display name from the email.
        return new Caller(reference, email, local, "(eShopOnWeb)");
    }
}

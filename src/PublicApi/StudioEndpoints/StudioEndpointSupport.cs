using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Studio;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

internal static class StudioEndpointSupport
{
    /// <summary>The longest one request may spend on the studio, retries included. The mobile app resends after it.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);

    /// <summary>A token that is cancelled when the caller goes away or the budget is spent.</summary>
    public static CancellationTokenSource WithBudget(CancellationToken requestAborted)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        return cts;
    }

    /// <summary>The caller, identified from the JWT (the token carries the user name; the account's email is used when it exists).</summary>
    public static async Task<StudioShopper> CurrentUserAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> users)
    {
        var name = principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name)) throw new StudioException(401, "The signed-in user could not be identified.");
        return await ShopperAsync(name, users) ?? Anonymous(name);
    }

    public static async Task<StudioShopper?> ShopperAsync(string nameEmailOrId, UserManager<ApplicationUser> users)
    {
        var user = await users.FindByNameAsync(nameEmailOrId)
                   ?? await users.FindByEmailAsync(nameEmailOrId)
                   ?? await users.FindByIdAsync(nameEmailOrId);
        return user is null ? null : new StudioShopper(user.UserName!.ToLowerInvariant(), user.Email ?? (user.UserName!.Contains('@') ? user.UserName : null));
    }

    // A signed token for a user name the identity store does not list still identifies a shopper.
    public static StudioShopper Anonymous(string name) => new(name.ToLowerInvariant(), name.Contains('@') ? name : null);
}

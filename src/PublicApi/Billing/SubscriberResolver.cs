using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Turns the authenticated caller into the billing system's view of them.
/// </summary>
public class SubscriberResolver
{
    private readonly UserManager<ApplicationUser> _userManager;

    public SubscriberResolver(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    /// <returns>Null when the token names no user.</returns>
    public async Task<Subscriber?> ResolveAsync(ClaimsPrincipal principal)
    {
        var claimedName = principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(claimedName))
        {
            return null;
        }

        var user = await _userManager.FindByNameAsync(claimedName);
        var userName = user?.UserName ?? claimedName;
        var email = string.IsNullOrWhiteSpace(user?.Email) ? userName : user!.Email!;

        // The user name, not the identity id: ids are regenerated whenever the database is re-seeded,
        // which would orphan the billing customer. Lower-cased because sign-in ignores case.
        var reference = userName.ToLowerInvariant();

        // The shop holds no real names, and the billing system requires both.
        var firstName = email.Split('@')[0];
        return new Subscriber(reference, email, firstName, "eShopOnWeb");
    }
}

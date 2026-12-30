using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public interface IBillingAccountResolver
{
    /// <summary>Resolves the JWT caller to their billing identity; <c>null</c> when the token's user no longer exists.</summary>
    Task<BillingAccount?> ResolveAsync(ClaimsPrincipal principal);
}

/// <summary>
/// Maps the authenticated eShopOnWeb user (the JWT carries the user name as <see cref="ClaimTypes.Name"/>)
/// to the Maxio customer reference. The reference is derived from the Identity user's immutable Id, so a
/// change of user name or e-mail never orphans the Maxio customer, and no e-mail address is used as a key.
/// </summary>
public sealed class BillingAccountResolver : IBillingAccountResolver
{
    public const string ReferencePrefix = "eshop-user-";

    private readonly UserManager<ApplicationUser> _userManager;

    public BillingAccountResolver(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    public async Task<BillingAccount?> ResolveAsync(ClaimsPrincipal principal)
    {
        var userName = principal.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrWhiteSpace(userName))
        {
            return null;
        }

        var user = await _userManager.FindByNameAsync(userName);
        if (user is null)
        {
            return null;
        }

        var email = string.IsNullOrWhiteSpace(user.Email) ? userName : user.Email;
        return new BillingAccount(ReferencePrefix + user.Id, user.UserName ?? userName, email);
    }
}

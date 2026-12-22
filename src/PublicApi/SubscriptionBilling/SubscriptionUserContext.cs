using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

/// <summary>
/// Resolves the caller from the JWT. Issued tokens carry the account user name in the
/// <see cref="ClaimTypes.Name"/> claim and no NameIdentifier claim, so the Identity user is
/// looked up by user name via <see cref="UserManager{TUser}"/>.
/// </summary>
public sealed class SubscriptionUserContext : ISubscriptionUserContext
{
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly UserManager<ApplicationUser> _userManager;

    public SubscriptionUserContext(IHttpContextAccessor httpContextAccessor, UserManager<ApplicationUser> userManager)
    {
        _httpContextAccessor = httpContextAccessor;
        _userManager = userManager;
    }

    public async Task<SubscriptionUser> GetAsync(CancellationToken cancellationToken = default)
    {
        var principal = _httpContextAccessor.HttpContext?.User
            ?? throw new SubscriptionBillingException("No authenticated caller.", 401);

        var userName = principal.FindFirst(ClaimTypes.Name)?.Value
            ?? principal.FindFirst("unique_name")?.Value
            ?? principal.FindFirst("name")?.Value
            ?? principal.Identity?.Name;

        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new SubscriptionBillingException("The access token does not carry a resolvable user name.", 401);
        }

        var user = await _userManager.FindByNameAsync(userName);
        if (user is null)
        {
            throw new SubscriptionBillingException("The access token refers to an unknown account.", 401);
        }

        var email = user.Email ?? user.UserName;

        // ApplicationUser carries no given/family names; derive them deterministically from the
        // account name so the Maxio customer record has its required first/last name fields
        // without inventing personal data.
        var parts = (email ?? userName).Split('@');
        var firstName = parts[0];
        var lastName = parts.Length > 1 ? parts[1] : userName;

        return new SubscriptionUser(user.Id, user.UserName, email ?? string.Empty, firstName, lastName);
    }
}
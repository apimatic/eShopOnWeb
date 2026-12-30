using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public interface IBillingCustomerResolver
{
    /// <summary>Maps the authenticated caller (from the JWT) to the identity of their Maxio customer.</summary>
    Task<BillingCustomerIdentity> ResolveAsync(ClaimsPrincipal principal);
}

public sealed class BillingCustomerResolver : IBillingCustomerResolver
{
    /// <summary>Prefix of the Maxio customer reference; the suffix is the immutable Identity user id.</summary>
    public const string ReferencePrefix = "eshop-user-";

    private readonly UserManager<ApplicationUser> _userManager;

    public BillingCustomerResolver(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    public async Task<BillingCustomerIdentity> ResolveAsync(ClaimsPrincipal principal)
    {
        // The PublicApi token carries the user name as its identity claim.
        var userName = principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
            throw BillingException.Unauthorized("The access token does not identify a user.");

        var user = await _userManager.FindByNameAsync(userName);
        if (user is null)
            throw BillingException.Unauthorized("The user in the access token no longer exists.");

        var email = !string.IsNullOrWhiteSpace(user.Email) ? user.Email!
            : userName.Contains('@') ? userName
            : null;
        if (email is null)
            throw BillingException.Rejected("A billing account needs an email address; this user has none.");

        var at = email.IndexOf('@');
        var firstName = at > 0 ? email[..at] : userName;

        // The reference is keyed on the user id (immutable), not the user name or email (both can change):
        // Maxio holds one customer per reference, which is what makes customer creation idempotent.
        return new BillingCustomerIdentity(ReferencePrefix + user.Id, email, firstName, "eShopOnWeb");
    }
}

using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// The billing identity of the caller, taken from the JWT only. The user name (the token's
/// <see cref="ClaimTypes.Name"/> claim) is the stable key; the Identity user id is not used
/// because it is not stable across in-memory database restarts.
/// </summary>
internal static class SubscriberIdentity
{
    public static string UserName(ClaimsPrincipal user)
    {
        var name = user.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrWhiteSpace(name))
        {
            // Authenticated but without the identity claim the token service issues.
            throw new BillingException(BillingErrorKind.InvalidRequest, "The access token does not identify a user.");
        }

        return name.Trim();
    }

    public static async Task<Subscriber> ResolveAsync(ClaimsPrincipal user, UserManager<ApplicationUser> userManager)
    {
        var userName = UserName(user);

        var account = await userManager.FindByNameAsync(userName);
        var email = account?.Email;
        if (string.IsNullOrWhiteSpace(email) && userName.Contains('@'))
        {
            // In this shop the user name is the e-mail address.
            email = userName;
        }

        if (string.IsNullOrWhiteSpace(email))
        {
            throw new BillingException(BillingErrorKind.InvalidRequest, "The account has no e-mail address to bill.");
        }

        return new Subscriber(userName, email.Trim());
    }
}

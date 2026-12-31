using System.Net.Mail;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Works out who is subscribing from the caller's token.
/// </summary>
public class SubscriberResolver
{
    private readonly UserManager<ApplicationUser> _userManager;

    public SubscriberResolver(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    public async Task<Subscriber> ResolveAsync(ClaimsPrincipal principal)
    {
        var userName = principal.Identity?.Name?.Trim();
        if (string.IsNullOrEmpty(userName))
        {
            throw new BadHttpRequestException("The access token does not identify a user.", StatusCodes.Status401Unauthorized);
        }

        var user = await _userManager.FindByNameAsync(userName);
        var email = user?.Email ?? (MailAddress.TryCreate(userName, out _) ? userName : null);

        // Keyed by username, as baskets and orders are. Lower-cased because sign-in ignores case and the
        // token carries whatever casing was typed, which must not turn one shopper into two customers.
        return new Subscriber(userName.ToLowerInvariant(), email);
    }
}

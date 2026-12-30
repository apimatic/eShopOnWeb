using System;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Resolves the eShopOnWeb user behind a JWT into the <see cref="Subscriber"/> billing calls are made for.</summary>
public interface ISubscriberResolver
{
    /// <returns>The subscriber, or null when the token carries no usable identity.</returns>
    Task<Subscriber?> ResolveAsync(ClaimsPrincipal principal);
}

public sealed class SubscriberResolver : ISubscriberResolver
{
    private readonly UserManager<ApplicationUser> _userManager;

    public SubscriberResolver(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    public async Task<Subscriber?> ResolveAsync(ClaimsPrincipal principal)
    {
        // The PublicApi token carries the user name as ClaimTypes.Name (see IdentityTokenClaimService).
        var userName = principal.Identity?.IsAuthenticated == true ? principal.Identity.Name : null;
        if (string.IsNullOrWhiteSpace(userName))
        {
            return null;
        }

        var user = await _userManager.FindByNameAsync(userName);
        var email = user?.Email ?? (userName.Contains('@') ? userName : null);
        if (string.IsNullOrWhiteSpace(email))
        {
            throw new SubscriptionBillingException(BillingFailureKind.InvalidRequest,
                "Your account has no email address; one is required to subscribe.");
        }

        var (firstName, lastName) = NamesFrom(email);
        return new Subscriber(CustomerReferenceFor(userName), email.Trim(), firstName, lastName);
    }

    /// <summary>
    /// The billing customer's stable key: the (unique, immutable) eShopOnWeb user name, normalised and prefixed so it
    /// cannot collide with customers other systems create on the same Maxio site.
    /// </summary>
    public static string CustomerReferenceFor(string userName) =>
        MaxioSubscriptionBillingService.CustomerReferencePrefix + userName.Trim().ToLowerInvariant();

    /// <summary>The identity store keeps no personal names, so derive them from the email's local part.</summary>
    internal static (string FirstName, string LastName) NamesFrom(string email)
    {
        var local = email.Split('@')[0];
        var parts = local.Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return ("eShop", "Customer");
        }

        var textInfo = CultureInfo.InvariantCulture.TextInfo;
        var first = textInfo.ToTitleCase(parts[0].ToLowerInvariant());
        var last = parts.Length > 1
            ? string.Join(' ', parts.Skip(1).Select(p => textInfo.ToTitleCase(p.ToLowerInvariant())))
            : "Customer";
        return (first, last);
    }
}

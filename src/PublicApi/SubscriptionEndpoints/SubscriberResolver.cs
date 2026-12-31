using System;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Turns the caller's token into the shopper that billing knows about. Nothing in the request body
/// can change who is being billed.
/// </summary>
public class SubscriberResolver
{
    private readonly UserManager<ApplicationUser> _userManager;

    public SubscriberResolver(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    /// <returns>Null when the token does not belong to an existing user.</returns>
    public async Task<Subscriber?> ResolveAsync(ClaimsPrincipal principal)
    {
        var tokenName = principal.Identity?.Name;
        if (string.IsNullOrEmpty(tokenName))
        {
            return null;
        }

        var user = await _userManager.FindByNameAsync(tokenName);
        if (user?.UserName == null)
        {
            return null;
        }

        // Keyed on the user name, as baskets and orders are (their BuyerId). The Identity id would not do:
        // the in-memory database issues a new one on every start, which would orphan the billing customer.
        // Lower-cased because the token carries the name exactly as the user typed it at sign-in.
        var reference = user.UserName.Trim().ToLowerInvariant();
        var email = user.Email ?? user.UserName;
        var (firstName, lastName) = NameFrom(email);

        return new Subscriber(reference, email, firstName, lastName);
    }

    // Maxio requires a first and last name, which eShopOnWeb does not collect.
    private static (string FirstName, string LastName) NameFrom(string email)
    {
        var parts = email.Split('@')[0]
            .Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(p => char.ToUpper(p[0], CultureInfo.InvariantCulture) + p[1..])
            .ToArray();

        return parts.Length switch
        {
            0 => ("eShopOnWeb", "Shopper"),
            1 => (parts[0], "Shopper"),
            _ => (parts[0], string.Join(' ', parts.Skip(1)))
        };
    }
}

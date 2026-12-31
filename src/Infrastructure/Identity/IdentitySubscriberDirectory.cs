using System;
using System.Globalization;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class IdentitySubscriberDirectory : ISubscriberDirectory
{
    private readonly UserManager<ApplicationUser> _userManager;

    public IdentitySubscriberDirectory(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    public async Task<Subscriber?> FindByUserNameAsync(string userName)
    {
        var user = await _userManager.FindByNameAsync(userName);
        if (user?.UserName is null) return null;

        // Keyed on the user name, like baskets and orders (BuyerId). The user id is not usable: the
        // in-memory database issues new ids on every run, which would duplicate billing customers.
        // Lower-cased because the token carries whatever casing was typed at sign-in.
        var reference = user.UserName.ToLowerInvariant();
        var email = user.Email ?? user.UserName;

        // Billing requires a first and last name, which this application does not collect.
        var localPart = email.Split('@')[0];
        var parts = localPart.Split(new[] { '.', '_', '-', '+' }, 2, StringSplitOptions.RemoveEmptyEntries);
        var firstName = parts.Length > 0 ? Capitalize(parts[0]) : "eShop";
        var lastName = parts.Length > 1 ? Capitalize(parts[1]) : "Shopper";

        return new Subscriber(reference, email, firstName, lastName);
    }

    private static string Capitalize(string value) =>
        char.ToUpper(value[0], CultureInfo.InvariantCulture) + value[1..];
}

using System;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Turns the authenticated caller (the JWT's name claim) into the billing customer's identity.
/// The reference is the eShopOnWeb user name, normalized — stable across restarts of the in-memory store, unlike the
/// Identity user id, which is regenerated whenever the users are re-seeded.
/// </summary>
public sealed class BillingShopperResolver
{
    private readonly UserManager<ApplicationUser> _userManager;

    public BillingShopperResolver(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    /// <summary>The caller's billing reference, or <c>null</c> when the token carries no name.</summary>
    public static string? ReferenceFor(ClaimsPrincipal principal)
    {
        var name = principal.FindFirstValue(ClaimTypes.Name);
        return string.IsNullOrWhiteSpace(name) ? null : name.Trim().ToLowerInvariant();
    }

    /// <summary>The caller as a billing customer, or <c>null</c> when they are not a known store user.</summary>
    public async Task<BillingShopper?> ResolveAsync(ClaimsPrincipal principal)
    {
        var reference = ReferenceFor(principal);
        if (reference is null)
        {
            return null;
        }

        var user = await _userManager.FindByNameAsync(reference);
        if (user is null)
        {
            return null;
        }

        var email = !string.IsNullOrWhiteSpace(user.Email) ? user.Email.Trim()
            : reference.Contains('@') ? reference
            : null;
        if (email is null)
        {
            return null;
        }

        var (firstName, lastName) = NamesFrom(email);
        return new BillingShopper(reference, email, firstName, lastName);
    }

    /// <summary>
    /// The store keeps no personal names, but the billing customer requires non-blank ones: derive them from the
    /// e-mail's local part ("jane.doe@…" → Jane / Doe; "demouser@…" → Demouser / Shopper).
    /// </summary>
    internal static (string FirstName, string LastName) NamesFrom(string email)
    {
        var local = email.Split('@')[0];
        var parts = local.Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(Capitalize)
            .ToArray();

        return parts.Length switch
        {
            0 => ("eShop", "Shopper"),
            1 => (parts[0], "Shopper"),
            _ => (parts[0], string.Join(' ', parts.Skip(1))),
        };
    }

    private static string Capitalize(string value) =>
        value.Length == 0 ? value : char.ToUpper(value[0], CultureInfo.InvariantCulture) + value[1..];
}

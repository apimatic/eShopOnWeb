using System;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Maps the authenticated caller (JWT <see cref="ClaimTypes.Name"/>) to the billing customer.
/// The customer reference is the normalized username: the token carries no user-id claim, and the
/// username — unlike the Identity row id — is stable across in-memory re-seeds.
/// </summary>
public static class Subscriber
{
    /// <summary>The stable billing reference for a username (trimmed, lower-case).</summary>
    public static string? ReferenceFor(ClaimsPrincipal user)
    {
        var name = user.Identity?.Name;
        return string.IsNullOrWhiteSpace(name) ? null : name.Trim().ToLowerInvariant();
    }

    /// <summary>Builds the billing customer for the caller; null when the token's user no longer exists.</summary>
    public static async Task<BillingCustomer?> ResolveAsync(ClaimsPrincipal user, UserManager<ApplicationUser> userManager)
    {
        var reference = ReferenceFor(user);
        if (reference is null)
        {
            return null;
        }

        var account = await userManager.FindByNameAsync(user.Identity!.Name!);
        if (account is null)
        {
            return null;
        }

        var email = string.IsNullOrWhiteSpace(account.Email) ? account.UserName! : account.Email;
        var (firstName, lastName) = NamesFrom(email);
        return new BillingCustomer(reference, email, firstName, lastName);
    }

    /// <summary>
    /// eShop accounts carry no personal names, but Maxio requires first and last name. Derive them from the
    /// e-mail local part ("jane.doe@x" → "Jane" / "Doe"); a single-token local part gets the last name "Customer".
    /// </summary>
    public static (string FirstName, string LastName) NamesFrom(string email)
    {
        var local = email.Split('@')[0];
        var parts = local.Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries);
        var textInfo = CultureInfo.InvariantCulture.TextInfo;

        if (parts.Length == 0)
        {
            return ("eShop", "Customer");
        }

        var first = textInfo.ToTitleCase(parts[0].ToLowerInvariant());
        var last = parts.Length > 1
            ? string.Join(" ", parts.Skip(1).Select(p => textInfo.ToTitleCase(p.ToLowerInvariant())))
            : "Customer";
        return (first, last);
    }
}

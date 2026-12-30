using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Derives the billing identity of the authenticated caller from the JWT.
/// The billing customer reference is the caller's Identity user name (the token's name claim), trimmed and lower-cased:
/// it is what the token carries, it is unique per user and it does not change, so one eShop user always maps to exactly
/// one Maxio customer — including across restarts of the in-memory development database, which regenerates user ids.
/// </summary>
public static class SubscriberResolver
{
    public static string? ReferenceOf(ClaimsPrincipal principal)
    {
        var name = principal.Identity?.IsAuthenticated == true ? principal.Identity.Name : null;
        return string.IsNullOrWhiteSpace(name) ? null : name.Trim().ToLowerInvariant();
    }

    public static async Task<Subscriber?> ResolveAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> userManager,
        string? firstName, string? lastName)
    {
        var reference = ReferenceOf(principal);
        if (reference is null)
        {
            return null;
        }

        var user = await userManager.FindByNameAsync(principal.Identity!.Name!);
        var email = user?.Email;
        if (string.IsNullOrWhiteSpace(email))
        {
            // eShop user names are e-mail addresses; fall back to it when the account has no separate e-mail.
            email = reference.Contains('@') ? reference : null;
        }
        if (email is null)
        {
            return null;
        }

        var localPart = email.Split('@')[0];
        return new Subscriber(
            reference,
            email,
            string.IsNullOrWhiteSpace(firstName) ? localPart : firstName.Trim(),
            string.IsNullOrWhiteSpace(lastName) ? "Shopper" : lastName.Trim());
    }
}

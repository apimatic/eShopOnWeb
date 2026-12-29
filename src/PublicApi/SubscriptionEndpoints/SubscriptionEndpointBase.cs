using System;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Shared identity resolution and failure mapping for the subscription endpoints.</summary>
internal static class SubscriptionEndpointSupport
{
    /// <summary>
    /// The caller is whoever the JWT says (ClaimTypes.Name = the eShop username). That username is the Maxio customer
    /// reference everywhere, so lookup and creation always agree.
    /// </summary>
    public static async Task<SubscriberIdentity?> ResolveAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> users)
    {
        var name = principal.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrWhiteSpace(name)) return null;

        var user = await users.FindByNameAsync(name);
        if (user is null) return null;

        var email = !string.IsNullOrWhiteSpace(user.Email) ? user.Email! : name;
        var first = email.Split('@')[0];
        return new SubscriberIdentity(name, email, string.IsNullOrWhiteSpace(first) ? name : first, "Shopper");
    }

    public static ActionResult ToResult(SubscriptionException ex) => ex.Kind switch
    {
        SubscriptionFailureKind.InvalidPlan => Problem(400, ex.Message),
        SubscriptionFailureKind.NotFound => Problem(404, ex.Message),
        SubscriptionFailureKind.Conflict => Problem(409, ex.Message),
        SubscriptionFailureKind.ProviderUnavailable => Problem(503, "Subscription billing is temporarily unavailable."),
        _ => Problem(502, "Subscription billing could not complete the request.")
    };

    private static ActionResult Problem(int status, string message) =>
        new ObjectResult(new { statusCode = status, message }) { StatusCode = status };
}

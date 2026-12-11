using System;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointSupport
{
    /// <summary>
    /// The caller's identity comes from the JWT only. The token's name claim (the unique, stable user name)
    /// is the billing customer reference; it never comes from the request.
    /// </summary>
    public static async Task<SubscriberIdentity?> ResolveSubscriberAsync(
        ClaimsPrincipal principal, UserManager<ApplicationUser> userManager)
    {
        var userName = principal.FindFirstValue(ClaimTypes.Name) ?? principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName)) return null;

        var user = await userManager.FindByNameAsync(userName);
        var email = !string.IsNullOrWhiteSpace(user?.Email) ? user!.Email! : userName;
        var local = email.Split('@')[0];
        var words = local.Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(w => CultureInfo.InvariantCulture.TextInfo.ToTitleCase(w.ToLowerInvariant()))
            .ToList();
        var first = words.Count > 0 ? words[0] : "Shopper";
        var last = words.Count > 1 ? string.Join(' ', words.Skip(1)) : "Shopper";

        return new SubscriberIdentity(userName.Trim().ToLowerInvariant(), email, first, last);
    }

    /// <summary>One mapping from failure kind to HTTP outcome for every subscription endpoint.</summary>
    public static IResult ToResult(SubscriptionException ex) => ex.Kind switch
    {
        SubscriptionFailureKind.InvalidRequest => Results.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest),
        SubscriptionFailureKind.Rejected => Results.Problem(ex.Message, statusCode: StatusCodes.Status422UnprocessableEntity),
        _ => Results.Problem(ex.Message, statusCode: StatusCodes.Status503ServiceUnavailable),
    };
}

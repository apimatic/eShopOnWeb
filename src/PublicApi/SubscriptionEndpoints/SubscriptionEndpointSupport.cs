using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointSupport
{
    /// <summary>The caller is whoever the JWT names; never anything from the body or route.</summary>
    public static async Task<SubscriberIdentity?> ResolveAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> users)
    {
        var name = principal.Identity?.Name;
        if (string.IsNullOrEmpty(name)) return null;
        var user = await users.FindByNameAsync(name);
        return user is null ? null : new SubscriberIdentity(user.Id, user.Email);
    }

    /// <summary>One mapping from failure kind to status, used by every subscription endpoint.</summary>
    public static IResult Failure(SubscriptionException ex) => ex.Kind switch
    {
        SubscriptionFailure.InvalidPlan => Problem(400, ex.Message),
        SubscriptionFailure.NotFound => Problem(404, ex.Message),
        SubscriptionFailure.Rejected => Problem(422, ex.Message),
        SubscriptionFailure.Throttled or SubscriptionFailure.Incomplete => Problem(503, ex.Message),
        SubscriptionFailure.Timeout => Problem(504, ex.Message),
        _ => Problem(502, ex.Message),
    };

    public static IResult Problem(int status, string message) =>
        Results.Json(new BlazorShared.Models.ErrorDetails { StatusCode = status, Message = message }, statusCode: status);

    public static async Task<IResult> Guard(Func<Task<IResult>> action)
    {
        try { return await action(); }
        catch (SubscriptionException ex) { return Failure(ex); }
    }
}

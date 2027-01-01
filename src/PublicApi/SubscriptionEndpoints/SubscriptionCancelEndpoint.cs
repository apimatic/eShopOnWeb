using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Cancels one of the caller's subscriptions</summary>
public class SubscriptionCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string subscriptionId, ClaimsPrincipal user, UserManager<ApplicationUser> users, ISubscriptionBillingService billing, CancellationToken ct)
                => await HandleAsync(subscriptionId, user, users, billing, ct))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(string subscriptionId, ClaimsPrincipal user, UserManager<ApplicationUser> users,
        ISubscriptionBillingService billing, CancellationToken ct)
    {
        if (!long.TryParse(subscriptionId, out var id))
        {
            return Results.BadRequest(new { statusCode = 400, message = "subscriptionId must be numeric." });
        }

        var caller = await SubscriptionCaller.ResolveAsync(user, users);
        if (caller is null)
        {
            return Results.Unauthorized();
        }

        var subscription = await billing.CancelAsync(caller, id, ct);
        return Results.Ok(new SubscriptionResponse { Subscription = SubscriptionDto.From(subscription) });
    }
}

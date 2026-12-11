using System.Security.Claims;
using System.Threading;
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

/// <summary>
/// Subscribes the calling user (identity from the JWT) to a plan. Idempotent per user + plan.
/// </summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, ClaimsPrincipal user, UserManager<ApplicationUser> users,
                ISubscriptionService subscriptions, CancellationToken ct) =>
            {
                var subscriber = await SubscriberResolver.ResolveAsync(user, users);
                if (subscriber is null) return Results.Unauthorized();

                var result = await subscriptions.SubscribeAsync(subscriber, request.PlanHandle, ct);
                var response = new SubscribeResponse(request.CorrelationId())
                {
                    Subscription = result.Subscription,
                    AlreadySubscribed = result.AlreadySubscribed,
                };
                return result.AlreadySubscribed
                    ? Results.Ok(response)
                    : Results.Created("api/my-subscriptions", response);
            })
            .Produces<SubscribeResponse>(StatusCodes.Status201Created)
            .Produces<SubscribeResponse>(StatusCodes.Status200OK)
            .WithTags("SubscriptionEndpoints");
    }
}

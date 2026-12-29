using System;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the signed-in shopper to a plan (idempotent: a repeat returns the existing subscription)
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (PlanHandleRequest request, ClaimsPrincipal user, SubscriptionService subscriptions, CancellationToken ct) =>
            {
                var response = new SubscriptionResponse(request.CorrelationId());
                var username = SubscriptionEndpointSupport.Username(user);
                if (username is null) return SubscriptionEndpointSupport.Unauthorized();
                try
                {
                    var (view, created) = await subscriptions.Subscribe(username, request.PlanHandle, ct);
                    response.Subscription = SubscriptionDto.From(view);
                    return created ? Results.Created($"api/my-subscriptions", response) : Results.Ok(response);
                }
                catch (MaxioException ex)
                {
                    return SubscriptionEndpointSupport.Failure(ex, response.CorrelationId());
                }
            })
            .Produces<SubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated user to a plan. Ensures a Maxio customer exists for the
/// user, enrolls them in the requested plan, and returns the resulting subscription
/// (plan / price / state / next billing date). Idempotent — repeated calls for the same
/// user + plan return the existing subscription instead of creating duplicates.
/// JWT-authenticated.
/// </summary>
public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (SubscribeRequest request, ISubscriptionService service) =>
            {
                return await HandleAsync(request, service);
            })
            .Accepts<SubscribeRequest>("application/json")
            .Produces<SubscribeResponse>(StatusCodes.Status201Created)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status422UnprocessableEntity)
            .WithTags("SubscriptionEndpoints")
            .WithName("Subscribe");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, ISubscriptionService service)
    {
        try
        {
            var subscription = await service.SubscribeAsync(request);
            var response = new SubscribeResponse(request.CorrelationId())
            {
                Subscription = subscription
            };

            // 201 when this request created the subscription; 200 when an existing one was
            // returned (idempotent re-subscribe).
            return subscription.Created
                ? Results.Created($"api/subscriptions/{subscription.Id}", response)
                : Results.Ok(response);
        }
        catch (Exception ex)
        {
            return SubscriptionExceptionMappings.ToResult(ex);
        }
    }
}
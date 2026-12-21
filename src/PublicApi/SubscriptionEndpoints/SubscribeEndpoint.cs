using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Subscribes the authenticated user to one of the offered plans.</summary>
public class SubscribeEndpoint : IEndpoint<IResult>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, HttpContext context, IMaxioSubscriptionService service) =>
            {
                var correlationId = request.CorrelationId();
                try
                {
                    var userId = context.User.FindFirst(ClaimTypes.Name)?.Value;
                    if (string.IsNullOrWhiteSpace(userId))
                    {
                        return SubscriptionEndpointErrors.ToResult(
                            new MaxioSubscriptionException(401, "A bearer token with a user identity is required."));
                    }

                    var subscription = await service.SubscribeAsync(
                        userId, userId, request.PlanHandle, correlationId, context.RequestAborted);
                    return Results.Created("api/my-subscriptions", new SubscribeResponse(correlationId)
                    {
                        Subscription = subscription
                    });
                }
                catch (MaxioSubscriptionException ex)
                {
                    return SubscriptionEndpointErrors.ToResult(ex);
                }
            })
            .Produces<SubscribeResponse>(StatusCodes.Status201Created)
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync() => Task.FromResult(Results.NotFound());
}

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

/// <summary>Lists the authenticated user's Maxio subscriptions.</summary>
public class MySubscriptionListEndpoint : IEndpoint<IResult>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext context, IMaxioSubscriptionService service) =>
            {
                var correlationId = Guid.NewGuid();
                try
                {
                    var userId = context.User.FindFirst(ClaimTypes.Name)?.Value;
                    if (string.IsNullOrWhiteSpace(userId))
                    {
                        return SubscriptionEndpointErrors.ToResult(
                            new MaxioSubscriptionException(401, "A bearer token with a user identity is required."));
                    }

                    var subscriptions = await service.GetMySubscriptionsAsync(
                        userId, correlationId, context.RequestAborted);
                    return Results.Ok(new MySubscriptionListResponse(correlationId)
                    {
                        Subscriptions = subscriptions
                    });
                }
                catch (MaxioSubscriptionException ex)
                {
                    return SubscriptionEndpointErrors.ToResult(ex);
                }
            })
            .Produces<MySubscriptionListResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync() => Task.FromResult(Results.NotFound());
}

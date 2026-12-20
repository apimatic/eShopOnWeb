using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Subscribes the authenticated shopper to a plan (idempotent per shopper and plan).</summary>
public class SubscriptionCreateEndpoint : IEndpoint<IResult, SubscriptionCommand, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, SubscriptionCreateRequest request, ISubscriptionService subscriptionService) =>
            {
                if (!SubscriptionUser.TryGetKey(user, out var userKey))
                {
                    return Results.Unauthorized();
                }

                if (string.IsNullOrWhiteSpace(request.ProductHandle))
                {
                    return Results.ValidationProblem(new Dictionary<string, string[]>
                    {
                        [nameof(request.ProductHandle)] = new[] { "A plan handle is required." }
                    });
                }

                var command = new SubscriptionCommand(userKey, request.ProductHandle.Trim(), request.CorrelationId());
                return await HandleAsync(command, subscriptionService);
            })
            .Produces<SubscriptionCreateResponse>(StatusCodes.Status201Created)
            .ProducesValidationProblem()
            .Produces(StatusCodes.Status401Unauthorized)
            .WithTags("SubscriptionEndpoints")
            .WithMetadata(new SwaggerOperationAttribute
            {
                Summary = "Subscribes to a plan",
                Description = "Creates or returns the shopper's subscription for the requested plan handle.",
                OperationId = "subscription.create"
            });
    }

    public async Task<IResult> HandleAsync(SubscriptionCommand request, ISubscriptionService subscriptionService)
    {
        var response = new SubscriptionCreateResponse(request.CorrelationId());
        var (subscription, created) = await subscriptionService.SubscribeAsync(request.UserKey, request.ProductHandle, default);

        response.Subscription = subscription;
        response.Created = created;

        return created
            ? Results.Created("api/my-subscriptions", response)
            : Results.Ok(response);
    }
}

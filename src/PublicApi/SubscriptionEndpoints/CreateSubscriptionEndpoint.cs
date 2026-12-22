using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Services.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated user to a plan. Ensures a Maxio customer exists for the
/// user (idempotent) and enrolls them; if a live subscription to the plan already exists,
/// that subscription is returned instead of creating a duplicate.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, IMaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (SubscribeRequestBody body, ClaimsPrincipal user, IMaxioSubscriptionService service, CancellationToken cancellationToken) =>
            {
                var request = new CreateSubscriptionRequest(body.ProductHandle, user.GetUserName(), cancellationToken);
                return await HandleAsync(request, service);
            })
            .Produces<CreateSubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, IMaxioSubscriptionService service)
    {
        var response = new CreateSubscriptionResponse(request.CorrelationId());

        if (string.IsNullOrWhiteSpace(request.UserName))
        {
            return Results.Problem(
                detail: "The access token does not contain a user identity.",
                title: "Unable to identify the caller",
                statusCode: StatusCodes.Status401Unauthorized);
        }

        if (string.IsNullOrWhiteSpace(request.ProductHandle))
        {
            return Results.Problem(
                detail: "A productHandle identifying the plan to subscribe to is required.",
                title: "Invalid subscription request",
                statusCode: StatusCodes.Status400BadRequest);
        }

        try
        {
            var subscription = await service.SubscribeAsync(request.UserName, request.ProductHandle, request.CancellationToken);
            response.Subscription = subscription;
        }
        catch (MaxioConfigurationException ex)
        {
            return Results.Problem(
                detail: ex.Message,
                title: "Maxio integration is not configured",
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        catch (MaxioApiException ex)
        {
            return MaxioProblemResults.FromMaxioException(ex);
        }

        return Results.Created($"api/subscriptions/{response.Subscription!.Id}", response);
    }
}
using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Subscribes the authenticated user to a plan (idempotent per user and plan).</summary>
public class SubscriptionCreateEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext context, CreateSubscriptionRequest request, ISubscriptionService subscriptionService) =>
            {
                // Identity always comes from the validated JWT, never from the request body.
                request.UserName = context.User.FindFirstValue(ClaimTypes.Name) ?? context.User.FindFirstValue("sub");
                request.RequestAborted = context.RequestAborted;
                return await HandleAsync(request, subscriptionService);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .WithMetadata(new SwaggerOperationAttribute
            {
                Summary = "Subscribe to a plan",
                Description = "Ensures a Maxio customer exists, then subscribes them to the requested plan. Repeating the call returns the same subscription.",
                Tags = new[] { "SubscriptionEndpoints" }
            })
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, ISubscriptionService subscriptionService)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(request.UserName))
            {
                return Results.Problem(title: "Unauthorized", detail: "No authenticated user was found.",
                    statusCode: StatusCodes.Status401Unauthorized);
            }

            var subscription = await subscriptionService.SubscribeAsync(request.UserName,
                request.PlanHandle ?? string.Empty, request.RequestAborted);

            var response = new CreateSubscriptionResponse(request.CorrelationId()) { Subscription = subscription };
            return Results.Created("/api/my-subscriptions", response);
        }
        catch (Exception ex) when (ex is SubscriptionPlanNotFoundException or MaxioCatalogException or MaxioApiException or ArgumentException)
        {
            return SubscriptionEndpointErrors.FromException(ex);
        }
    }
}

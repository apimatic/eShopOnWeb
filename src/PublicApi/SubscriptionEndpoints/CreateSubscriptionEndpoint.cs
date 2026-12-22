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
/// Subscribes the authenticated shopper to a plan in Maxio Advanced Billing.
/// Ensures a Maxio customer exists for the shopper (idempotently), then
/// subscribes them to the plan. Repeated calls for the same plan return the
/// existing subscription instead of creating a duplicate.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, IMaxioSubscriptionService, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, IMaxioSubscriptionService subscriptionService, HttpContext httpContext) =>
            {
                return await HandleAsync(request, subscriptionService, httpContext);
            })
            .Produces<CreateSubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
        CreateSubscriptionRequest request,
        IMaxioSubscriptionService subscriptionService,
        HttpContext httpContext)
    {
        var username = CurrentShopper.GetUsername(httpContext.User);
        if (string.IsNullOrWhiteSpace(username))
        {
            return Results.Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(request.PlanHandle) && request.PlanId is null)
        {
            return Results.BadRequest(new
            {
                StatusCode = StatusCodes.Status400BadRequest,
                Message = "Either 'planHandle' or 'planId' must be provided. List available plans with GET /api/subscription-plans."
            });
        }

        var result = await subscriptionService.SubscribeAsync(username, request.PlanHandle, request.PlanId);

        var response = new CreateSubscriptionResponse(request.CorrelationId())
        {
            Subscription = result.Subscription.ToDto(),
            AlreadySubscribed = !result.Created
        };

        return result.Created
            ? Results.Created($"api/subscriptions/{result.Subscription.SubscriptionId}", response)
            : Results.Ok(response);
    }
}
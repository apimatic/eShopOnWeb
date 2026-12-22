using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated caller to a plan. Ensures a Maxio customer exists for
/// the eShopOnWeb user (idempotently, keyed on the user's identity id) and enrolls them
/// in the plan. If the caller already has a live subscription to the plan, the existing
/// subscription is returned instead of creating a duplicate (safe against double clicks).
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, IMaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, HttpContext httpContext, IMaxioSubscriptionService subscriptionService) =>
            {
                // The caller's identity comes from the JWT — never from the request body.
                var username = CurrentUser.GetUsername(httpContext);
                if (string.IsNullOrEmpty(username))
                {
                    return Results.Unauthorized();
                }

                return await HandleAsync(new CreateSubscriptionRequest(request.PlanHandle, username), subscriptionService);
            })
           .Produces<CreateSubscriptionResponse>()
           .Produces(StatusCodes.Status401Unauthorized)
           .Produces(StatusCodes.Status404NotFound)
           .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, IMaxioSubscriptionService subscriptionService)
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return Results.BadRequest(new { message = "planHandle is required." });
        }

        var result = await subscriptionService.SubscribeAsync(request.Username, request.PlanHandle);

        switch (result.Status)
        {
            case MaxioSubscribeStatus.UserNotFound:
                return Results.Unauthorized();
            case MaxioSubscribeStatus.PlanNotFound:
                return Results.NotFound(new { message = $"Plan '{request.PlanHandle}' is not offered by the configured product family." });
        }

        var response = new CreateSubscriptionResponse(request.CorrelationId())
        {
            Subscription = result.Subscription!.ToDto(),
            AlreadyExisted = result.AlreadyExisted
        };

        return Results.Ok(response);
    }
}
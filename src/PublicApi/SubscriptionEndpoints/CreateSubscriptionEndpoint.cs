using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribe the signed-in shopper to a plan
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, ClaimsPrincipal user, ShopperResolver shoppers,
                ISubscriptionService subscriptions) =>
            {
                request.Shopper = await shoppers.ResolveAsync(user);
                return await HandleAsync(request, subscriptions);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status404NotFound)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, ISubscriptionService subscriptions)
    {
        if (request.Shopper is null) return Results.Unauthorized();

        var planHandle = request.PlanHandle?.Trim();
        if (string.IsNullOrEmpty(planHandle))
        {
            // Written the same way as the errors from ExceptionMiddleware.
            var error = new ErrorDetails { StatusCode = StatusCodes.Status400BadRequest, Message = "planHandle is required." };
            return Results.Content(error.ToString(), "application/json", statusCode: error.StatusCode);
        }

        // Deliberately not tied to the request being aborted: see SubscriptionService.
        var result = await subscriptions.SubscribeAsync(request.Shopper, planHandle, CancellationToken.None);

        var response = new CreateSubscriptionResponse(request.CorrelationId())
        {
            Subscription = SubscriptionDto.From(result.Subscription),
            AlreadySubscribed = !result.Created
        };
        return result.Created
            ? Results.Created("api/my-subscriptions", response)
            : Results.Ok(response);
    }
}

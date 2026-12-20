using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated shopper to a plan in the configured Maxio catalog.
/// Safe to retry: repeated calls for the same shopper and plan return the existing subscription.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ISubscriptionService, ShopperResolver>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, ISubscriptionService subscriptionService, ShopperResolver shopperResolver) =>
                await HandleAsync(request, subscriptionService, shopperResolver))
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, ISubscriptionService subscriptionService,
        ShopperResolver shopperResolver)
    {
        var cancellationToken = shopperResolver.RequestAborted;
        var shopper = await shopperResolver.ResolveAsync();
        if (shopper is null) return Results.Unauthorized();

        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return Results.BadRequest(new { error = "PlanHandle is required." });
        }

        try
        {
            var subscription = await subscriptionService.SubscribeAsync(shopper, request.PlanHandle, cancellationToken);
            var response = new CreateSubscriptionResponse(request.CorrelationId()) { Subscription = subscription };

            return subscription.AlreadySubscribed
                ? Results.Ok(response)
                : Results.Created("/api/my-subscriptions", response);
        }
        catch (SubscriptionRequestException ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
    }
}

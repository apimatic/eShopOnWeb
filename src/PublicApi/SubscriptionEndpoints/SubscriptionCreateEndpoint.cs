using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the logged-in shopper to a plan. Idempotent: re-subscribing to a plan
/// the shopper already holds returns the existing subscription.
/// </summary>
public class SubscriptionCreateEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, MaxioSubscriptionService, CurrentShopperService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, MaxioSubscriptionService subscriptionService, CurrentShopperService currentShopper) =>
            {
                return await HandleAsync(request, subscriptionService, currentShopper);
            })
           .Produces<SubscribeResponse>()
           .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
        CreateSubscriptionRequest request,
        MaxioSubscriptionService subscriptionService,
        CurrentShopperService currentShopper)
    {
        var response = new SubscribeResponse(request.CorrelationId());

        var shopper = await currentShopper.GetAsync();
        var result = await subscriptionService.SubscribeAsync(shopper, request.ProductHandle);

        response.Subscription = SubscriptionDto.FromSubscription(result.Subscription);
        response.AlreadySubscribed = result.AlreadyExisted;

        return Results.Ok(response);
    }
}
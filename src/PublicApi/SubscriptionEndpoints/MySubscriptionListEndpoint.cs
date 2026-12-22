using System.Linq;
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
/// Lists the subscriptions of the logged-in shopper.
/// </summary>
public class MySubscriptionListEndpoint : IEndpoint<IResult, MaxioSubscriptionService, CurrentShopperService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (MaxioSubscriptionService subscriptionService, CurrentShopperService currentShopper) =>
            {
                return await HandleAsync(subscriptionService, currentShopper);
            })
           .Produces<ListMySubscriptionsResponse>()
           .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
        MaxioSubscriptionService subscriptionService,
        CurrentShopperService currentShopper)
    {
        var response = new ListMySubscriptionsResponse();

        var shopper = await currentShopper.GetAsync();
        var subscriptions = await subscriptionService.GetMySubscriptionsAsync(shopper);

        response.Subscriptions.AddRange(subscriptions.Select(SubscriptionDto.FromSubscription));

        return Results.Ok(response);
    }
}
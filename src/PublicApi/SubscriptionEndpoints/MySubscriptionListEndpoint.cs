using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// List the signed-in shopper's subscriptions
/// </summary>
public class MySubscriptionListEndpoint : IEndpoint<IResult, ListMySubscriptionsRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, ShopperResolver shoppers, ISubscriptionService subscriptions) =>
            {
                var shopper = await shoppers.ResolveAsync(user);
                return await HandleAsync(new ListMySubscriptionsRequest(shopper), subscriptions);
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ListMySubscriptionsRequest request, ISubscriptionService subscriptions)
    {
        if (request.Shopper is null) return Results.Unauthorized();

        var response = new ListMySubscriptionsResponse(request.CorrelationId());

        var items = await subscriptions.ListSubscriptionsAsync(request.Shopper);
        response.Subscriptions.AddRange(items.Select(SubscriptionDto.From));

        return Results.Ok(response);
    }
}

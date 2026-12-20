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
/// Lists the authenticated shopper's subscriptions as reported by Maxio.
/// </summary>
public class MySubscriptionListEndpoint : IEndpoint<IResult, ISubscriptionService, ShopperResolver, CancellationToken>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService subscriptionService, ShopperResolver shopperResolver, CancellationToken cancellationToken) =>
                await HandleAsync(subscriptionService, shopperResolver, cancellationToken))
            .Produces<MySubscriptionListResponse>()
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ISubscriptionService subscriptionService, ShopperResolver shopperResolver,
        CancellationToken cancellationToken)
    {
        var shopper = await shopperResolver.ResolveAsync();
        if (shopper is null) return Results.Unauthorized();

        var subscriptions = await subscriptionService.ListForShopperAsync(shopper, cancellationToken);
        return Results.Ok(new MySubscriptionListResponse { Subscriptions = subscriptions });
    }
}

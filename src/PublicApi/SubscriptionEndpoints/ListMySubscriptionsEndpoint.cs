using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class ListMySubscriptionsEndpoint : IEndpoint<IResult, HttpContext, ISubscriptionBilling>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions", HandleAsync)
            .WithSubscriptionDefaults()
            .Produces<ListMySubscriptionsResponse>();
    }

    public async Task<IResult> HandleAsync(HttpContext context, ISubscriptionBilling billing)
    {
        var shopper = await context.GetShopperAsync();
        if (shopper == null)
        {
            return Results.Unauthorized();
        }

        var subscriptions = await billing.GetSubscriptionsAsync(shopper.Id, context.RequestAborted);
        return Results.Ok(new ListMySubscriptionsResponse { Subscriptions = subscriptions });
    }
}

public sealed class ListMySubscriptionsResponse : BaseResponse
{
    public required IReadOnlyList<Subscription> Subscriptions { get; init; }
}

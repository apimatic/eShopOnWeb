using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class MySubscriptionsEndpoint : IEndpoint<IResult, HttpContext, ISubscriptionBilling>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions", HandleAsync)
            .AsSubscriptionEndpoint()
            .Produces<MySubscriptionsResponse>();
    }

    public async Task<IResult> HandleAsync(HttpContext context, ISubscriptionBilling billing)
    {
        var shopper = await context.GetShopperAsync();
        if (shopper == null) return Results.Unauthorized();

        var subscriptions = await billing.ListAsync(shopper.Id, context.RequestAborted);
        return Results.Ok(new MySubscriptionsResponse(subscriptions));
    }
}

public class MySubscriptionsResponse(IReadOnlyList<Subscription> subscriptions) : BaseResponse
{
    public IReadOnlyList<Subscription> Subscriptions { get; } = subscriptions;
}

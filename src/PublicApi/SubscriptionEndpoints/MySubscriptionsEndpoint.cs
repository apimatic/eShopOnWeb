using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, HttpContext, ISubscriptionBilling>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions", HandleAsync)
            .ForShopper()
            .Produces<MySubscriptionsResponse>();
    }

    public async Task<IResult> HandleAsync(HttpContext context, ISubscriptionBilling billing)
    {
        var user = await context.GetShopperAsync();
        if (user == null)
            return Results.Unauthorized();

        var subscriptions = await billing.GetSubscriptionsAsync(user.Id, context.RequestAborted);
        return Results.Ok(new MySubscriptionsResponse { Subscriptions = subscriptions });
    }
}

public sealed class MySubscriptionsResponse : BaseResponse
{
    public required IReadOnlyList<Subscription> Subscriptions { get; init; }
}

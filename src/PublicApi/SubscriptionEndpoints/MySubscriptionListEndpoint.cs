using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class MySubscriptionListEndpoint : IEndpoint<IResult, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/my-subscriptions", (Func<HttpContext, Task<IResult>>)HandleAsync)
            .RequireAuthorization(SubscriptionRoutes.RequireBearer())
            .WithName("ListMySubscriptions")
            .WithTags("Subscriptions")
            .Produces<MySubscriptionsResponse>();

    public Task<IResult> HandleAsync(HttpContext context) =>
        SubscriptionRoutes.ExecuteAsync(context,
            async (billing, user, ct) => Results.Ok(await billing.ListMineAsync(user.Id, ct)));
}

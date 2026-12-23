using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionPlanListEndpoint : IEndpoint<IResult, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscription-plans", (Func<HttpContext, Task<IResult>>)HandleAsync)
            .RequireAuthorization(SubscriptionRoutes.RequireBearer())
            .WithName("ListSubscriptionPlans")
            .WithTags("Subscriptions")
            .Produces<SubscriptionPlansResponse>();

    public Task<IResult> HandleAsync(HttpContext context) =>
        SubscriptionRoutes.ExecuteAsync(context,
            async (billing, _, ct) => Results.Ok(await billing.ListPlansAsync(ct)));
}

using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public sealed class ListMySubscriptionsEndpoint : IEndpoint<IResult, HttpContext, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        BillingEndpointFilter.Configure(app.MapGet("api/my-subscriptions",
            (HttpContext context, MaxioBillingService billing) => HandleAsync(context, billing)))
            .Produces<IReadOnlyList<SubscriptionDetails>>();

    public async Task<IResult> HandleAsync(HttpContext context, MaxioBillingService billing)
    {
        var user = await billing.GetAccountAsync(context.User);
        return Results.Ok(await billing.ListSubscriptionsAsync(user.Id, context.RequestAborted));
    }
}

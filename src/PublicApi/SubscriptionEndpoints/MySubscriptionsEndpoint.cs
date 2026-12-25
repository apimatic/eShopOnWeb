using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class MySubscriptionsEndpoint : IEndpoint<IResult, HttpContext, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapGet("api/my-subscriptions", HandleAsync)
        .ForShopper().Produces<SubscriptionList>();

    public async Task<IResult> HandleAsync(HttpContext context, ISubscriptionService billing) =>
        Results.Ok(await billing.AccountAsync(context.Shopper().Id, context.RequestAborted));
}

using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public sealed class ListSubscriptionPlansEndpoint : IEndpoint<IResult, HttpContext, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        BillingEndpointFilter.Configure(app.MapGet("api/subscription-plans",
            (HttpContext context, MaxioBillingService billing) => HandleAsync(context, billing)))
            .Produces<IReadOnlyList<SubscriptionPlan>>();

    public async Task<IResult> HandleAsync(HttpContext context, MaxioBillingService billing) =>
        Results.Ok(await billing.ListPlansAsync(context.RequestAborted));
}

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class ListSubscriptionPlansEndpoint : IEndpoint<IResult, SubscriptionService, CancellationToken>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans", HandleAsync)
            .RequireAuthorization(SubscriptionAuthentication.Policy)
            .AddEndpointFilter<SubscriptionEndpointFilter>()
            .Produces<IReadOnlyList<SubscriptionPlanDto>>()
            .WithTags("Subscriptions");
    }

    public async Task<IResult> HandleAsync(SubscriptionService subscriptions, CancellationToken cancellationToken)
    {
        return Results.Ok(await subscriptions.GetPlansAsync(cancellationToken));
    }
}

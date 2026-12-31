using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanListEndpoint : IEndpoint<IResult, ISubscriptionBilling, CancellationToken>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans", HandleAsync)
            .AsSubscriptionEndpoint()
            .Produces<ListSubscriptionPlansResponse>();
    }

    public async Task<IResult> HandleAsync(ISubscriptionBilling billing, CancellationToken cancellationToken)
    {
        var plans = await billing.ListPlansAsync(cancellationToken);
        return Results.Ok(new ListSubscriptionPlansResponse(plans));
    }
}

public class ListSubscriptionPlansResponse(IReadOnlyList<SubscriptionPlan> plans) : BaseResponse
{
    public IReadOnlyList<SubscriptionPlan> Plans { get; } = plans;
}

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class ListSubscriptionPlansEndpoint : IEndpoint<IResult, ISubscriptionBilling, CancellationToken>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans", HandleAsync)
            .WithSubscriptionDefaults()
            .Produces<ListSubscriptionPlansResponse>();
    }

    public async Task<IResult> HandleAsync(ISubscriptionBilling billing, CancellationToken cancellationToken)
    {
        var plans = await billing.GetPlansAsync(cancellationToken);
        return Results.Ok(new ListSubscriptionPlansResponse { Plans = plans });
    }
}

public sealed class ListSubscriptionPlansResponse : BaseResponse
{
    public required IReadOnlyList<SubscriptionPlan> Plans { get; init; }
}

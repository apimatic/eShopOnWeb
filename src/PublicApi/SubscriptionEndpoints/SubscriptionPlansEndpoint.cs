using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans", HandleAsync)
            .Produces<SubscriptionPlan[]>()
            .WithSubscriptionBilling();
    }

    private static async Task<IResult> HandleAsync(
        MaxioSubscriptionService billing, CancellationToken cancellationToken)
    {
        return Results.Ok(await billing.ListPlansAsync(cancellationToken));
    }
}

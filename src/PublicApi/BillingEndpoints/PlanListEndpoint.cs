using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// Lists the plans a shopper can subscribe to.
/// </summary>
public class PlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            async (MaxioBillingService billing, ClaimsPrincipal user, CancellationToken cancellationToken) =>
            {
                return Results.Ok(await billing.ListPlansAsync(user, cancellationToken));
            })
            .Produces<PlanListResponse>()
            .WithTags("BillingEndpoints");
    }
}

using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Maxio.Endpoints;

public class PlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            (MaxioBillingService billing, CancellationToken ct) =>
                MaxioEndpointResults.ExecuteAsync(ct, async token =>
                {
                    var result = await billing.ListPlansAsync(token);
                    return Results.Ok(result);
                }))
            .Produces<PlanListResult>()
            .WithTags("PlanEndpoints");
    }
}

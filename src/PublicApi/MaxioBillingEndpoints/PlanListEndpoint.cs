using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.MaxioBilling;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.MaxioBillingEndpoints;

/// <summary>
/// List the plans a shopper can subscribe to.
/// </summary>
public class PlanListEndpoint : IEndpoint<IResult, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
                async (MaxioBillingService billing) => await HandleAsync(billing))
            .Produces<PlanListDto>()
            .WithTags("PlanEndpoints");
    }

    public async Task<IResult> HandleAsync(MaxioBillingService billing)
    {
        var plans = await billing.ListPlansAsync(billing.RequestAborted);
        return Results.Ok(plans);
    }
}

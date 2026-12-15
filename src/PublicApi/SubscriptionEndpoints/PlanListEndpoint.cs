using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the plans a shopper can subscribe to.
/// </summary>
public class PlanListEndpoint : IEndpoint<IResult, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            async (MaxioBillingService service) => await HandleAsync(service))
            .Produces<PlanListDto>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(MaxioBillingService service)
    {
        try
        {
            return Results.Ok(await service.ListPlansAsync());
        }
        catch (BillingException ex)
        {
            return ApiResults.Failure(ex);
        }
    }
}

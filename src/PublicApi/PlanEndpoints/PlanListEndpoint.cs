using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PlanEndpoints;

/// <summary>
/// Lists the plans a shopper can subscribe to.
/// </summary>
public class PlanListEndpoint : IEndpoint<IResult>
{
    private readonly MaxioBillingService _billing;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public PlanListEndpoint(MaxioBillingService billing, IHttpContextAccessor httpContextAccessor)
    {
        _billing = billing;
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            async () => await HandleAsync())
            .Produces<PlansResponse>()
            .WithTags("PlanEndpoints");
    }

    public async Task<IResult> HandleAsync()
    {
        try
        {
            var plans = await _billing.ListPlansAsync(BillingHttp.RequestAborted(_httpContextAccessor));
            return Results.Ok(plans);
        }
        catch (BillingException exception)
        {
            return BillingHttp.Problem(exception);
        }
    }
}

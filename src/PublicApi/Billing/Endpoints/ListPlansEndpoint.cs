using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Billing.Endpoints;

public sealed class ListPlansEndpoint : BillingEndpoint<NoRequest>, IEndpoint<IResult, NoRequest, ClaimsPrincipal>
{
    private readonly MaxioBillingService _billing;

    public ListPlansEndpoint(MaxioBillingService billing)
    {
        _billing = billing;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
                async (ClaimsPrincipal user) => await HandleAsync(NoRequest.Value, user))
            .Produces<ListPlansResponse>()
            .WithTags("Billing");
    }
    public async Task<IResult> HandleAsync(NoRequest request, ClaimsPrincipal user) => await ExecuteAsync(request, user);


    protected override async Task<IResult> HandleCoreAsync(NoRequest request, ClaimsPrincipal user)
    {
        var (plans, truncated) = await _billing.ListPlansAsync();
        return Results.Ok(new ListPlansResponse { Plans = plans.ToList(), Truncated = truncated });
    }
}

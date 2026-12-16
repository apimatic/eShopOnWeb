using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.MaxioBilling.Endpoints;

public class ListPlansEndpoint : IEndpoint<IResult, ListPlansRequest, MaxioBillingService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public ListPlansEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            async (MaxioBillingService billing) => await HandleAsync(new ListPlansRequest(), billing))
            .Produces<ListPlansResponse>()
            .WithTags("MaxioBillingEndpoints");
    }

    public async Task<IResult> HandleAsync(ListPlansRequest request, MaxioBillingService billing)
    {
        var cancellationToken = _httpContextAccessor.HttpContext?.RequestAborted ?? CancellationToken.None;
        var response = await billing.ListPlansAsync(cancellationToken);
        return Results.Ok(response);
    }
}

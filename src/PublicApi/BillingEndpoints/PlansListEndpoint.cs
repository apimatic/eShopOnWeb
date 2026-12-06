using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// Lists the plans the shopper can subscribe to
/// </summary>
public record PlansListRequest(CancellationToken Ct);

public class PlansListEndpoint : IEndpoint<IResult, PlansListRequest, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (MaxioBillingService svc, CancellationToken ct) =>
            {
                return await HandleAsync(new PlansListRequest(ct), svc);
            })
            .Produces<PlansResponse>()
            .WithTags("BillingEndpoints");
    }

    public async Task<IResult> HandleAsync(PlansListRequest r, MaxioBillingService svc)
    {
        return Results.Ok(await svc.ListPlansAsync(r.Ct));
    }
}

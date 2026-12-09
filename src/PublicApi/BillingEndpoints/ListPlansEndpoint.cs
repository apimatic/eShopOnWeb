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
/// Lists the plans a shopper can subscribe to
/// </summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CancellationToken ct, MaxioBillingService svc) =>
            {
                return await HandleAsync(ct, svc);
            })
            .Produces<ListPlansResponse>()
            .WithTags("BillingEndpoints");
    }

    public async Task<IResult> HandleAsync(CancellationToken ct, MaxioBillingService svc)
    {
        var r = await svc.ListPlansAsync(ct);
        return Results.Ok(r);
    }
}

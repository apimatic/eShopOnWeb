using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;
/// <summary>Lists the plans a shopper can subscribe to</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = BillingEndpointExtensions.Scheme)] async (MaxioBillingService svc, CancellationToken ct) =>
                await HandleAsync(svc, ct))
            .Produces<object>()
            .WithTags("BillingEndpoints");
    }

    public async Task<IResult> HandleAsync(MaxioBillingService svc, CancellationToken ct) =>
        Results.Ok(new { plans = await svc.ListPlansAsync(ct) });
}


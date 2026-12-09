using System;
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
public class PlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (MaxioBillingService billing, CancellationToken ct) =>
                await HandleAsync(ct, billing))
            .Produces<PlanListDto>()
            .WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(CancellationToken ct, MaxioBillingService billing) =>
        BillingEndpointSupport.Run(async () => Results.Ok(await billing.ListPlansAsync(ct)));
}

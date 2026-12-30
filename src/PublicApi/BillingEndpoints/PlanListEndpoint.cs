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
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, BillingService billing, CancellationToken ct) => await HandleAsync(user, billing, ct))
            .Produces<PlanListDto>()
            .WithTags("PlanEndpoints");
    }

    public async Task<IResult> HandleAsync(ClaimsPrincipal user, BillingService billing, CancellationToken ct)
    {
        Caller.Name(user);
        return Results.Ok(await billing.ListPlans(ct));
    }
}

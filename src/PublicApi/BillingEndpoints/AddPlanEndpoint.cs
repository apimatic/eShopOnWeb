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

public record AddPlanRequest(string? Name, decimal MonthlyPrice, string? Brand);

/// <summary>
/// Staff: add a plan
/// </summary>
public class AddPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (AddPlanRequest request, BillingService svc, CancellationToken ct) =>
            Results.Ok(await svc.AddPlanAsync(request.Name, request.MonthlyPrice, request.Brand, ct)))
            .Produces<PlanDto>()
            .WithTags("BillingEndpoints");
    }
}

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
/// Adds a plan (staff)
/// </summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreatePlanRequestBody request, BillingService billing, CancellationToken ct) => await HandleAsync(request, billing, ct))
            .Produces<PlanDto>()
            .WithTags("AdminPlanEndpoints");
    }

    public async Task<IResult> HandleAsync(CreatePlanRequestBody request, BillingService billing, CancellationToken ct)
    {
        var plan = await billing.CreatePlan(request.Name, request.ResolvePrice(), request.ResolveBrand(), ct);
        return Results.Created($"api/plans/{plan.Handle}", plan);
    }
}

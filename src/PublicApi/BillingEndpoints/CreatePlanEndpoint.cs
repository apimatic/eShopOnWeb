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

public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, int? BrandId);

/// <summary>
/// Staff: adds a plan under one of the catalog brands
/// </summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (CreatePlanRequest request, MaxioBillingService billing, CancellationToken ct) =>
                await HandleAsync(request, billing, ct))
            .Produces<PlanDto>()
            .WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(CreatePlanRequest request, MaxioBillingService billing, CancellationToken ct) =>
        BillingEndpointSupport.Run(async () =>
        {
            var (plan, created) = await billing.CreatePlanAsync(request?.Name, request?.MonthlyPrice, request?.BrandId, ct);
            return created ? Results.Created("api/plans", plan) : Results.Ok(plan);
        });
}

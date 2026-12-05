using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PlanEndpoints;

public class CreatePlanRequest : BaseRequest
{
    public string? Name { get; set; }
    public decimal MonthlyPrice { get; set; }
    public int BrandId { get; set; }
}

/// <summary>
/// Staff add a plan (a Maxio product) belonging to one of the catalog brands
/// </summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (CreatePlanRequest request, BillingService billing, IRepository<CatalogBrand> brands, CancellationToken ct) =>
                await HandleAsync(request, billing, brands, ct))
            .Produces<PlanResponse>(StatusCodes.Status201Created)
            .WithTags("PlanEndpoints");
    }

    public async Task<IResult> HandleAsync(CreatePlanRequest request, BillingService billing, IRepository<CatalogBrand> brands, CancellationToken ct)
    {
        var brand = await brands.GetByIdAsync(request.BrandId, ct);
        if (brand == null) throw new BillingException(422, $"Brand {request.BrandId} is not in the catalog.");
        var plan = await billing.CreatePlan(request.Name, request.MonthlyPrice, brand.Id, brand.Brand, ct);
        var response = new PlanResponse(request.CorrelationId()) { Plan = plan };
        return Results.Created("api/plans", response);
    }
}

using System;
using System.Globalization;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PlanEndpoints;

/// <summary>
/// Staff add a plan (name, monthly price, brand)
/// </summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreatePlanRequest request, MaxioBillingService billing, CancellationToken ct) =>
            {
                return await HandleAsync(request, billing, ct);
            })
            .Produces<PlanDto>(StatusCodes.Status201Created)
            .WithTags("PlanEndpoints");
    }

    public async Task<IResult> HandleAsync(CreatePlanRequest request, MaxioBillingService billing, CancellationToken ct)
    {
        var plan = await billing.CreatePlanAsync(request.Name, request.MonthlyPrice, request.CatalogBrandId, request.Brand, ct);
        return Results.Created($"api/plans/{plan.Handle}", plan);
    }
}

public class CreatePlanRequest : BaseRequest
{
    public string? Name { get; set; }

    /// <summary>Monthly price in the site's main currency (for example 9.99).</summary>
    public decimal? MonthlyPrice { get; set; }

    /// <summary>The catalog brand, by id...</summary>
    public int? CatalogBrandId { get; set; }

    /// <summary>...or by name.</summary>
    public string? Brand { get; set; }
}

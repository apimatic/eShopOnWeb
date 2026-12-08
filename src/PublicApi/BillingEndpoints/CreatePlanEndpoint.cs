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

public class CreatePlanRequest
{
    public string? Name { get; set; }
    public decimal MonthlyPrice { get; set; }
    public int BrandId { get; set; }
}

/// <summary>
/// Staff: adds a plan with its name, monthly price and catalog brand
/// </summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreatePlanRequest request, MaxioBillingService billing, CancellationToken ct) => await HandleAsync(request, billing, ct))
            .Produces<PlanDto>(StatusCodes.Status201Created)
            .WithTags("BillingEndpoints");
    }

    public async Task<IResult> HandleAsync(CreatePlanRequest request, MaxioBillingService billing, CancellationToken ct)
    {
        var plan = await billing.CreatePlanAsync(request.Name, request.MonthlyPrice, request.BrandId, ct);
        return Results.Created($"api/plans/{plan.Id}", plan);
    }
}

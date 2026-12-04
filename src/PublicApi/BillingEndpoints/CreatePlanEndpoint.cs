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
/// Staff: adds a plan to a catalog brand
/// </summary>
public class CreatePlanEndpoint : IEndpoint<IResult, CreatePlanRequest, HttpContext, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreatePlanRequest request, HttpContext http, MaxioBillingService billing) =>
            {
                return await HandleAsync(request, http, billing);
            })
            .Produces<PlanDto>()
            .WithTags("BillingEndpoints");
    }

    public async Task<IResult> HandleAsync(CreatePlanRequest request, HttpContext http, MaxioBillingService billing)
    {
        var (plan, created) = await billing.BoundedAsync(ct => billing.CreatePlanAsync(request.Name, request.MonthlyPrice, request.BrandId, ct), http.RequestAborted);
        return created ? Results.Created($"api/plans/{plan.PlanId}", plan) : Results.Ok(plan);
    }
}

using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// Staff: add a plan
/// </summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (CreatePlanRequest request, IBillingService billing, CancellationToken ct) =>
                await BillingEndpointSupport.ExecuteAsync(async () => request is null || string.IsNullOrWhiteSpace(request.Name) || request.Price is null || string.IsNullOrWhiteSpace(request.Brand) ? BillingEndpointSupport.Problem(400, "name, price and brand are required.") : Results.Json(await billing.CreatePlanAsync(request.Name, request.Price.Value, request.Brand, ct), statusCode: 201)))
           .Produces<PlanDto>()
           .WithTags("BillingEndpoints");
    }
}

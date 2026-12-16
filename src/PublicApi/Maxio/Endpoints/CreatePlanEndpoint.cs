using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Maxio.Endpoints;

public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreatePlanRequest request, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                await MaxioEndpointResults.ExecuteAsync(ct, async token =>
                {
                    var username = MaxioEndpointResults.RequireUsername(user);
                    var plan = await billing.CreatePlanAsync(
                        username,
                        new CreatePlanInput(request.Name, request.MonthlyPrice, request.BrandId, request.Brand, request.Description),
                        token);
                    return Results.Created($"api/plans/{plan.Handle}", plan);
                }))
            .Produces<PlanDto>(StatusCodes.Status201Created)
            .WithTags("AdminEndpoints");
    }
}

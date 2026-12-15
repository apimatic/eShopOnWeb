using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.AdminPlanEndpoints;

/// <summary>
/// Staff add a plan under a brand in the shop catalog.
/// </summary>
public class AdminPlanCreateEndpoint : IEndpoint<IResult, CreatePlanRequest, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS,
                AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreatePlanRequest request, MaxioBillingService billing, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(request, billing, cancellationToken);
            })
            .Produces<PlanResponse>()
            .WithTags("AdminPlanEndpoints");
    }

    public Task<IResult> HandleAsync(CreatePlanRequest request, MaxioBillingService billing) =>
        HandleAsync(request, billing, CancellationToken.None);

    public async Task<IResult> HandleAsync(
        CreatePlanRequest request,
        MaxioBillingService billing,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
        {
            return Results.BadRequest(new { message = "A plan name is required." });
        }

        if (request.MonthlyPrice < 0)
        {
            return Results.BadRequest(new { message = "The monthly price cannot be negative." });
        }

        try
        {
            var plan = await billing.CreatePlanAsync(
                request.BrandId,
                request.Name,
                request.MonthlyPrice,
                cancellationToken);
            return Results.Ok(new PlanResponse { Plan = plan });
        }
        catch (MaxioApiException ex)
        {
            return MaxioEndpointResults.FromException(ex);
        }
    }
}

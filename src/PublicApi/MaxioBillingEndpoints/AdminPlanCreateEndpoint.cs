using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.MaxioBilling;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.MaxioBillingEndpoints;

/// <summary>
/// Staff add a plan with its name, monthly price and brand.
/// </summary>
public class AdminPlanCreateEndpoint : IEndpoint<IResult, CreatePlanRequest, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
                [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS,
                    AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                (CreatePlanRequest request, MaxioBillingService billing) => await HandleAsync(request, billing))
            .Produces<PlanDto>()
            .WithTags("AdminPlanEndpoints");
    }

    public async Task<IResult> HandleAsync(CreatePlanRequest request, MaxioBillingService billing)
    {
        var priceInCents = request.MonthlyPriceInCents
            ?? (long)Math.Round((request.MonthlyPrice ?? 0m) * 100m, MidpointRounding.AwayFromZero);
        var plan = await billing.CreatePlanAsync(
            new CreatePlanInput(request.Name, priceInCents, request.BrandId, request.Brand),
            billing.RequestAborted);
        return Results.Created($"api/admin/plans/{plan.Id}", plan);
    }
}

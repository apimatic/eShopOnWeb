using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Staff add a plan with its name, monthly price and shop catalog brand.
/// </summary>
public class AdminCreatePlanEndpoint : IEndpoint<IResult, CreatePlanRequest, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS,
                AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreatePlanRequest request, MaxioBillingService service) => await HandleAsync(request, service))
            .Produces<PlanDto>(StatusCodes.Status201Created)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreatePlanRequest request, MaxioBillingService service)
    {
        try
        {
            var price = request.MonthlyPrice != 0 ? request.MonthlyPrice : request.Price;
            if (request.MonthlyPriceInCents is int monthlyCents)
            {
                price = monthlyCents / 100m;
            }

            if (request.PriceInCents is int cents)
            {
                price = cents / 100m;
            }

            var dto = await service.CreatePlanAsync(
                request.BrandId, request.Brand, request.Name, price);
            return Results.Created($"api/admin/plans/{dto.Id}", dto);
        }
        catch (BillingException ex)
        {
            return ApiResults.Failure(ex);
        }
    }
}

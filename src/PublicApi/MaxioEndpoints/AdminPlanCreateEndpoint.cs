using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.PublicApi.MaxioBilling;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.MaxioEndpoints;

/// <summary>
/// Adds a plan for staff, in a brand from the shop's catalog.
/// </summary>
public class AdminPlanCreateEndpoint : IEndpoint<IResult, AdminCreatePlanBody, MaxioGateway>
{
    private readonly IRepository<CatalogBrand> _brandRepository;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public AdminPlanCreateEndpoint(IRepository<CatalogBrand> brandRepository, IHttpContextAccessor httpContextAccessor)
    {
        _brandRepository = brandRepository;
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
                [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS,
                    AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                (AdminCreatePlanBody request, MaxioGateway gateway) =>
                {
                    return await HandleAsync(request, gateway);
                })
            .Produces<PlanResponse>()
            .WithTags("MaxioEndpoints");
    }

    public async Task<IResult> HandleAsync(AdminCreatePlanBody request, MaxioGateway gateway)
    {
        var cancellationToken = MaxioEndpointUser.RequestToken(_httpContextAccessor);
        var brand = await _brandRepository.GetByIdAsync(request.BrandId);
        if (brand is null)
        {
            throw MaxioBillingException.BadRequest($"Unknown brand {request.BrandId}.");
        }

        var product = await gateway.CreatePlanAsync(brand, request.Name, request.MonthlyPrice, cancellationToken);

        var response = new PlanResponse(request.CorrelationId())
        {
            Plan = new PlanDto
            {
                Id = product.Id ?? 0,
                Handle = product.Handle ?? string.Empty,
                Name = product.Name ?? request.Name,
                Description = product.Description,
                PriceInCents = product.PriceInCents ?? 0,
                Interval = product.Interval,
                IntervalUnit = product.IntervalUnit?.Value,
                BrandId = brand.Id,
                BrandName = brand.Brand
            }
        };
        return Results.Created($"api/plans/{response.Plan.Id}", response);
    }
}

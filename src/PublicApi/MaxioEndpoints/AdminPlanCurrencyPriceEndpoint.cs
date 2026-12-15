using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.PublicApi.MaxioBilling;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.MaxioEndpoints;

/// <summary>
/// Prices a plan in another currency for staff.
/// </summary>
public class AdminPlanCurrencyPriceEndpoint : IEndpoint<IResult, AdminCurrencyPriceRequest, MaxioGateway>
{
    private readonly IRepository<CatalogBrand> _brandRepository;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public AdminPlanCurrencyPriceEndpoint(
        IRepository<CatalogBrand> brandRepository,
        IHttpContextAccessor httpContextAccessor)
    {
        _brandRepository = brandRepository;
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId}/currency-prices",
                [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS,
                    AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                (int planId, [FromBody] CurrencyPriceBody body, MaxioGateway gateway) =>
                {
                    return await HandleAsync(
                        new AdminCurrencyPriceRequest(planId, body.Currency, body.Price),
                        gateway);
                })
            .Produces<CurrencyPriceResponseDto>()
            .WithTags("MaxioEndpoints");
    }

    public async Task<IResult> HandleAsync(AdminCurrencyPriceRequest request, MaxioGateway gateway)
    {
        var cancellationToken = MaxioEndpointUser.RequestToken(_httpContextAccessor);
        var brands = await _brandRepository.ListAsync();
        var plan = await gateway.RequirePlanByIdAsync(request.PlanId, brands, cancellationToken);
        var currencyPrice = await gateway.AddCurrencyPriceAsync(
            plan,
            request.Currency,
            request.Price,
            cancellationToken);

        var response = new CurrencyPriceResponseDto(request.CorrelationId())
        {
            Id = currencyPrice.Id,
            Currency = currencyPrice.Currency,
            Price = currencyPrice.Price,
            Role = currencyPrice.Role?.Value,
            ProductPricePointId = currencyPrice.ProductPricePointId
        };
        return Results.Ok(response);
    }
}

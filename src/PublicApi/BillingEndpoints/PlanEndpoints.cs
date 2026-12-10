using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// Lists the plans a shopper can subscribe to
/// </summary>
public class PlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (BillingService billing, CancellationToken ct) => await HandleAsync(billing, ct))
            .Produces<PlanListDto>()
            .WithTags("BillingEndpoints");
    }

    public async Task<IResult> HandleAsync(BillingService billing, CancellationToken ct)
    {
        return Results.Ok(await billing.ListPlansAsync(ct));
    }
}

public class CreatePlanRequest : BaseRequest
{
    public string? Name { get; set; }
    public decimal MonthlyPrice { get; set; }
    public int BrandId { get; set; }
}

/// <summary>
/// Staff add a plan (name, monthly price and a brand of the shop's catalog)
/// </summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreatePlanRequest request, BillingService billing, IReadRepository<CatalogBrand> brands, CancellationToken ct) =>
                await HandleAsync(request, billing, brands, ct))
            .Produces<PlanDto>(StatusCodes.Status201Created)
            .WithTags("BillingEndpoints");
    }

    public async Task<IResult> HandleAsync(CreatePlanRequest request, BillingService billing, IReadRepository<CatalogBrand> brands, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Name)) throw new BillingException(400, "The plan name is required.");
        if (request.MonthlyPrice < 0) throw new BillingException(400, "The monthly price cannot be negative.");

        var brand = await brands.GetByIdAsync(request.BrandId, ct);
        if (brand is null) throw new BillingException(400, $"Brand {request.BrandId} is not in the catalog.");

        var plan = await billing.CreatePlanAsync(request.Name.Trim(), request.MonthlyPrice, brand.Id, brand.Brand, ct);
        return Results.Created($"api/plans/{plan.PlanId}", plan);
    }
}

public class CreateCurrencyPriceRequest : BaseRequest
{
    public string? Currency { get; set; }
    public decimal Price { get; set; }
}

/// <summary>
/// Staff price a plan in another currency
/// </summary>
public class CreateCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int planId, CreateCurrencyPriceRequest request, BillingService billing, CancellationToken ct) =>
                await HandleAsync(planId, request, billing, ct))
            .Produces<CurrencyPriceDto>()
            .WithTags("BillingEndpoints");
    }

    public async Task<IResult> HandleAsync(int planId, CreateCurrencyPriceRequest request, BillingService billing, CancellationToken ct)
    {
        var currency = request.Currency?.Trim();
        if (currency is null || currency.Length != 3 || !char.IsLetter(currency[0]) || !char.IsLetter(currency[1]) || !char.IsLetter(currency[2]))
            throw new BillingException(400, "The currency must be a three-letter ISO code.");
        if (request.Price <= 0) throw new BillingException(400, "The price must be greater than zero.");

        return Results.Ok(await billing.SetCurrencyPriceAsync(planId, currency, request.Price, ct));
    }
}

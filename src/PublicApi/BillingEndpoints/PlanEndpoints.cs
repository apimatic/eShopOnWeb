using System.Linq;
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
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (MaxioBillingService billing, IReadRepository<CatalogBrand> brands) =>
            {
                var visible = await billing.ListVisiblePlans();
                var brandList = await brands.ListAsync();
                var plans = visible.Plans.Select(p =>
                {
                    int? brandId = int.TryParse(p.AccountingCode, out var b) ? b : null;
                    var brand = brandList.FirstOrDefault(x => x.Id == brandId);
                    return new PlanDto(p.Id, p.Handle, p.Name, p.Description, p.PriceInCents, p.PriceInCents / 100m,
                        brand?.Id, brand?.Brand);
                }).ToList();
                return Results.Ok(new ListPlansResponse(plans, visible.Truncated));
            })
            .Produces<ListPlansResponse>()
            .WithTags("PlanEndpoints");
    }
}

/// <summary>
/// Staff add a plan (name, monthly price, catalog brand)
/// </summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreatePlanRequest request, MaxioBillingService billing, IReadRepository<CatalogBrand> brands) =>
            {
                var brand = await brands.GetByIdAsync(request.BrandId);
                if (brand is null)
                    throw new BillingException(422, $"Brand {request.BrandId} is not in the catalog");
                var p = await billing.CreatePlan(request.Name, request.MonthlyPrice, brand.Id);
                var dto = new PlanDto(p.Id, p.Handle, p.Name, p.Description, p.PriceInCents, p.PriceInCents / 100m, brand.Id, brand.Brand);
                return Results.Created($"api/plans/{p.Handle}", dto);
            })
            .Produces<PlanDto>(StatusCodes.Status201Created)
            .WithTags("PlanEndpoints");
    }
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
            (int planId, CurrencyPriceRequest request, MaxioBillingService billing) =>
            {
                var prices = await billing.SetCurrencyPrice(planId, request.Currency, request.Price);
                return Results.Ok(prices.Select(x => new CurrencyPriceDto(x.Id, x.Currency, x.Price, x.FormattedPrice)));
            })
            .Produces<CurrencyPriceDto[]>()
            .WithTags("PlanEndpoints");
    }
}

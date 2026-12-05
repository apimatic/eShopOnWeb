using System.Threading;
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

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public record CreatePlanRequest(string? Name, decimal? Price, int? BrandId);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? Date);

/// <summary>Staff-only billing endpoints (administrator role from the JWT).</summary>
public class AdminBillingEndpoints : IEndpoint
{
    private const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    private const string Scheme = JwtBearerDefaults.AuthenticationScheme;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans", [Authorize(Roles = Admin, AuthenticationSchemes = Scheme)] async (CreatePlanRequest body, MaxioGateway g, IRepository<CatalogBrand> brands, CancellationToken ct) =>
            {
                if (body.BrandId is not int brandId)
                    return Results.Json(new { statusCode = 400, message = "brandId is required." }, statusCode: 400);
                if (body.Price is not decimal price)
                    return Results.Json(new { statusCode = 400, message = "price is required." }, statusCode: 400);
                // The plan's brand must be one of the shop's catalog brands.
                var brand = await brands.GetByIdAsync(brandId, ct);
                if (brand == null)
                    return Results.Json(new { statusCode = 422, message = "brandId is not a brand in the catalog." }, statusCode: 422);
                return await BillingEndpointSupport.Run(() => g.CreatePlan(body.Name ?? "", price, brand.Id, brand.Brand, ct), 201);
            })
            .WithTags("BillingEndpoints");

        app.MapPost("api/admin/plans/{planId:int}/currency-prices", [Authorize(Roles = Admin, AuthenticationSchemes = Scheme)] (int planId, CurrencyPriceRequest body, MaxioGateway g, CancellationToken ct) =>
                body.Price is not decimal price
                    ? Task.FromResult(Results.Json(new { statusCode = 400, message = "price is required." }, statusCode: 400))
                    : BillingEndpointSupport.Run(() => g.AddCurrencyPrice(planId, body.Currency ?? "", price, ct), 201))
            .WithTags("BillingEndpoints");

        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date", [Authorize(Roles = Admin, AuthenticationSchemes = Scheme)] (int subscriptionId, NextBillingDateRequest body, MaxioGateway g, CancellationToken ct) =>
                BillingEndpointSupport.Run(() => g.SetNextBillingDate(subscriptionId, body.Date, ct)))
            .WithTags("BillingEndpoints");
    }
}

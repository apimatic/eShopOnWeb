using System;
using System.Globalization;
using System.Linq;
using System.Threading;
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

public class CreatePlanRequest : BaseRequest
{
    public string? Name { get; set; }
    public decimal MonthlyPrice { get; set; }
    /// <summary>Id of a brand in the catalog (see GET api/catalog-brands) ...</summary>
    public int? BrandId { get; set; }
    /// <summary>... or its name.</summary>
    public string? Brand { get; set; }
}

public class CurrencyPriceRequest : BaseRequest
{
    public string? Currency { get; set; }
    public decimal Price { get; set; }
}

public class NextBillingDateRequest : BaseRequest
{
    public string? Date { get; set; }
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
            (CreatePlanRequest request, MaxioGateway billing, IRepository<CatalogBrand> brands, CancellationToken ct) =>
            {
                if (string.IsNullOrWhiteSpace(request.Name)) throw new BillingException(400, "name is required.");
                if (request.MonthlyPrice <= 0) throw new BillingException(422, "monthlyPrice must be greater than zero.");
                if (request.BrandId == null && string.IsNullOrWhiteSpace(request.Brand)) throw new BillingException(400, "brandId or brand is required.");

                // invariant: the brand must be one of the shop's catalog brands
                var catalogBrands = await brands.ListAsync(ct);
                var brand = request.BrandId != null
                    ? catalogBrands.FirstOrDefault(b => b.Id == request.BrandId)
                    : catalogBrands.FirstOrDefault(b => string.Equals(b.Brand, request.Brand!.Trim(), StringComparison.OrdinalIgnoreCase));
                if (brand == null) throw new BillingException(422, "Unknown brand. Use a brand from GET api/catalog-brands.");

                var plan = await billing.CreatePlanAsync(request.Name.Trim(), request.MonthlyPrice, brand.Brand, ct);
                return Results.Created($"api/plans#{plan.Handle}", plan);
            })
           .Produces<PlanDto>(StatusCodes.Status201Created)
           .WithTags("AdminBillingEndpoints");
    }
}

/// <summary>
/// Staff price a plan in another currency
/// </summary>
public class CreateCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId:long}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (long planId, CurrencyPriceRequest request, MaxioGateway billing, CancellationToken ct) =>
                Results.Ok(await billing.SetCurrencyPriceAsync(planId, request.Currency, request.Price, ct)))
           .Produces<CurrencyPriceResult>()
           .WithTags("AdminBillingEndpoints");
    }
}

/// <summary>
/// Staff set the date a subscriber is next billed
/// </summary>
public class SetNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, NextBillingDateRequest request, MaxioGateway billing, CancellationToken ct) =>
            {
                if (!DateTime.TryParseExact(request.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                    throw new BillingException(400, "date is required and must look like YYYY-MM-DD.");
                return Results.Ok(await billing.SetNextBillingDateAsync(subscriptionId, date, ct));
            })
           .Produces<SubscriptionDto>()
           .WithTags("AdminBillingEndpoints");
    }
}

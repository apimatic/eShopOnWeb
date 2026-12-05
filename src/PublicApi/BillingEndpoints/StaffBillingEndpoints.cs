using System;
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
using static Microsoft.eShopWeb.PublicApi.BillingEndpoints.BillingEndpointSupport;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public class CreatePlanRequest
{
    public string? Name { get; set; }
    public decimal? Price { get; set; }
    public decimal? MonthlyPrice { get; set; }
    public int? BrandId { get; set; }
    public string? Brand { get; set; }
}

public class CurrencyPriceRequest
{
    public string? Currency { get; set; }
    public decimal? Price { get; set; }
}

public class NextBillingDateRequest
{
    public string? Date { get; set; }
    public string? NextBillingDate { get; set; }
}

/// <summary>Staff: add a plan</summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (CreatePlanRequest request, MaxioBillingService billing, IReadRepository<CatalogBrand> brands, CancellationToken ct) =>
                Guard(async () =>
                {
                    var brandId = request.BrandId;
                    if (brandId == null && !string.IsNullOrWhiteSpace(request.Brand))
                    {
                        var all = await brands.ListAsync(ct);
                        brandId = all.FirstOrDefault(b => string.Equals(b.Brand, request.Brand.Trim(), StringComparison.OrdinalIgnoreCase))?.Id;
                        if (brandId == null) return Refuse(400, $"Brand '{request.Brand}' is not a brand in the catalog.");
                    }
                    var plan = await billing.CreatePlan(request.Name, request.Price ?? request.MonthlyPrice, brandId, ct);
                    return Results.Created($"api/admin/plans/{plan.PlanId}", plan);
                }))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Staff: price a plan in another currency</summary>
public class CreateCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (string planId, CurrencyPriceRequest request, MaxioBillingService billing, CancellationToken ct) =>
                Guard(async () => !int.TryParse(planId, out var id)
                    ? Refuse(404, "Plan not found.")
                    : Results.Ok(await billing.CreateCurrencyPrice(id, request.Currency, request.Price, ct))))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Staff: set the date a subscriber is next billed</summary>
public class SetNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (string subscriptionId, NextBillingDateRequest request, MaxioBillingService billing, CancellationToken ct) =>
                Guard(async () =>
                {
                    if (!TryParseDate(request.Date ?? request.NextBillingDate, out var date))
                        return Refuse(400, "The date must be a real calendar date in the form YYYY-MM-DD.");
                    if (!int.TryParse(subscriptionId, out var id)) return Refuse(404, "Subscription not found.");
                    return Results.Ok(await billing.SetNextBillingDate(id, date, ct));
                }))
            .WithTags("BillingEndpoints");
    }
}

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public class CreatePlanRequest
{
    public string? Name { get; set; }

    /// <summary>Monthly price in major units (for example 9.99).</summary>
    public decimal? Price { get; set; }

    /// <summary>Id of one of the shop's catalog brands.</summary>
    public int? BrandId { get; set; }

    /// <summary>Alias: a catalog brand's id or name.</summary>
    public string? Brand { get; set; }
}

public class CurrencyPriceRequest
{
    public string? Currency { get; set; }
    public decimal? Price { get; set; }
}

public class NextBillingDateRequest
{
    /// <summary>The date as YYYY-MM-DD.</summary>
    public string? Date { get; set; }

    /// <summary>Accepted as an alias of <see cref="Date"/>.</summary>
    public string? NextBillingDate { get; set; }
}

internal static class AdminAuth
{
    public const string Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
}

/// <summary>Staff add a plan under one of the catalog brands.</summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
                [Authorize(Roles = AdminAuth.Roles, AuthenticationSchemes = AdminAuth.Scheme)] async (CreatePlanRequest request, PlanAdminService service, IRepository<CatalogBrand> brands, CancellationToken ct) =>
                {
                    var brandId = request.BrandId;
                    if (brandId is null && !string.IsNullOrWhiteSpace(request.Brand))
                    {
                        if (int.TryParse(request.Brand, out var parsed)) brandId = parsed;
                        else
                        {
                            var all = await brands.ListAsync(ct);
                            brandId = all.FirstOrDefault(b => string.Equals(b.Brand, request.Brand.Trim(), StringComparison.OrdinalIgnoreCase))?.Id;
                            if (brandId is null) throw BillingException.BadRequest($"Brand '{request.Brand}' is not in the catalog.");
                        }
                    }
                    var plan = await service.CreatePlanAsync(request.Name, request.Price, brandId, ct);
                    return Results.Created($"api/plans", plan);
                })
            .Produces<PlanDto>(StatusCodes.Status201Created)
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Staff price a plan in another currency.</summary>
public class CreateCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId}/currency-prices",
                [Authorize(Roles = AdminAuth.Roles, AuthenticationSchemes = AdminAuth.Scheme)] async (int planId, CurrencyPriceRequest request, PlanAdminService service, CancellationToken ct) =>
                    Results.Ok(await service.SetCurrencyPriceAsync(planId, request.Currency, request.Price, ct)))
            .Produces<CurrencyPriceDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Staff set the date a subscriber is next billed.</summary>
public class SetNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
                [Authorize(Roles = AdminAuth.Roles, AuthenticationSchemes = AdminAuth.Scheme)] async (int subscriptionId, NextBillingDateRequest request, SubscriptionService service, CancellationToken ct) =>
                    Results.Ok(await service.SetNextBillingDateAsync(subscriptionId, string.IsNullOrWhiteSpace(request.Date) ? request.NextBillingDate : request.Date, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

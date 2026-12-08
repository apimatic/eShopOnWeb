using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, string? Brand, int? CatalogBrandId);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? Date);

/// <summary>Staff add a plan (name, monthly price, catalog brand).</summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (CreatePlanRequest request, MaxioBillingService billing, HttpContext ctx) =>
            {
                var dto = await billing.CreatePlan(request.Name, request.MonthlyPrice, request.Brand, request.CatalogBrandId, ctx.RequestAborted);
                return Results.Created("api/plans", dto);
            })
            .Produces<CreatedPlanDto>(201).WithTags("BillingEndpoints");
    }
}

/// <summary>Staff price a plan in another currency.</summary>
public class CurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (int planId, CurrencyPriceRequest request, MaxioBillingService billing, HttpContext ctx) =>
                Results.Ok(await billing.SetCurrencyPrice(planId, request.Currency, request.Price, ctx.RequestAborted)))
            .Produces<CurrencyPriceDto>().WithTags("BillingEndpoints");
    }
}

/// <summary>Staff set the date a subscriber is next billed.</summary>
public class NextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (int subscriptionId, NextBillingDateRequest request, MaxioBillingService billing, HttpContext ctx) =>
                Results.Ok(await billing.SetNextBillingDate(subscriptionId, request.Date, ctx.RequestAborted)))
            .Produces<BillingDateDto>().WithTags("BillingEndpoints");
    }
}

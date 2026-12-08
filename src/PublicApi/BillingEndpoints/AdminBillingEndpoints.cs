using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, int? BrandId);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? Date);

/// <summary>Adds a plan (staff)</summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (CreatePlanRequest request, MaxioBilling billing, CancellationToken ct) =>
            {
                var plan = await billing.CreatePlan(request.Name, request.MonthlyPrice, request.BrandId, ct);
                return Results.Created("api/plans", plan);
            })
            .Produces<PlanDto>(201).WithTags("BillingEndpoints");
    }
}

/// <summary>Prices a plan in another currency (staff)</summary>
public class SetCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int planId, CurrencyPriceRequest request, MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(await billing.SetCurrencyPrice(planId, request.Currency, request.Price, ct)))
            .Produces<CurrencyPriceDto>().WithTags("BillingEndpoints");
    }
}

/// <summary>Sets the date a subscriber is next billed (staff)</summary>
public class SetNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, NextBillingDateRequest request, MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(await billing.SetNextBillingDate(subscriptionId, request.Date, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

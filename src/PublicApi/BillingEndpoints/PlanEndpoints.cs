using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>Lists the plans a shopper can subscribe to</summary>
public class PlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (BillingService billing, CancellationToken ct) => Results.Ok(await billing.ListPlansAsync(ct)))
            .Produces<PlansResponse>()
            .WithTags("BillingEndpoints");
    }
}

public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, int? BrandId, string? Brand);

/// <summary>Staff add a plan (name, monthly price, brand)</summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreatePlanRequest request, BillingService billing, CancellationToken ct) =>
            {
                var r = await billing.CreatePlanAsync(new BillingService.CreatePlanInput(request.Name, request.MonthlyPrice, request.BrandId, request.Brand), ct);
                return Results.Json(r.Body, statusCode: r.Status);
            })
            .Produces<PlanDto>(201)
            .WithTags("BillingEndpoints");
    }
}

public record CurrencyPriceRequest(string? Currency, decimal? Price);

/// <summary>Staff price a plan in another currency</summary>
public class CreateCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int planId, CurrencyPriceRequest request, BillingService billing, CancellationToken ct) =>
            {
                var r = await billing.SetCurrencyPriceAsync(planId, request.Currency, request.Price, ct);
                return Results.Json(r.Body, statusCode: r.Status);
            })
            .Produces<CurrencyPriceDto>()
            .WithTags("BillingEndpoints");
    }
}

public record NextBillingDateRequest(string? Date);

/// <summary>Staff set the date a subscriber is next billed</summary>
public class SetNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, NextBillingDateRequest request, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.SetNextBillingDateAsync(subscriptionId, request.Date, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

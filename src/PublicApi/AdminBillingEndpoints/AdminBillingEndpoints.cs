using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.AdminBillingEndpoints;

public class CreatePlanRequest
{
    public string? Name { get; set; }
    public decimal? MonthlyPrice { get; set; }
    public string? Brand { get; set; }
}

public class CurrencyPriceRequest
{
    public string? Currency { get; set; }
    public decimal? Price { get; set; }
}

public class NextBillingDateRequest
{
    public DateOnly? Date { get; set; }
}

/// <summary>Staff add a plan</summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreatePlanRequest request, BillingService billing, CancellationToken ct) => await HandleAsync(request, billing, ct))
            .Produces<PlanDto>(StatusCodes.Status201Created)
            .WithTags("AdminBillingEndpoints");
    }

    public async Task<IResult> HandleAsync(CreatePlanRequest request, BillingService billing, CancellationToken ct)
    {
        var plan = await billing.CreatePlanAsync(request.Name, request.MonthlyPrice, request.Brand, ct);
        return Results.Created("api/plans", plan);
    }
}

/// <summary>Staff price a plan in another currency</summary>
public class CurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int planId, CurrencyPriceRequest request, BillingService billing, CancellationToken ct) => await HandleAsync(planId, request, billing, ct))
            .Produces<CurrencyPriceDto>(StatusCodes.Status201Created)
            .WithTags("AdminBillingEndpoints");
    }

    public async Task<IResult> HandleAsync(int planId, CurrencyPriceRequest request, BillingService billing, CancellationToken ct)
    {
        var price = await billing.AddCurrencyPriceAsync(planId, request.Currency, request.Price, ct);
        return Results.Created($"api/admin/plans/{planId}/currency-prices", price);
    }
}

/// <summary>Staff set the date a subscriber is next billed</summary>
public class NextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, NextBillingDateRequest request, BillingService billing, CancellationToken ct) => await HandleAsync(subscriptionId, request, billing, ct))
            .Produces<SubscriptionDto>()
            .WithTags("AdminBillingEndpoints");
    }

    public async Task<IResult> HandleAsync(int subscriptionId, NextBillingDateRequest request, BillingService billing, CancellationToken ct)
        => Results.Ok(await billing.SetNextBillingDateAsync(subscriptionId, request.Date, ct));
}

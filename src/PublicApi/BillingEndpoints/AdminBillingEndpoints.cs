using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>Staff add a plan (name, monthly price, catalog brand)</summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (CreatePlanRequestBody request, MaxioBillingService billing, CancellationToken ct) =>
                await BillingResults.Run(() => billing.CreatePlan(request.Name, request.MonthlyPrice, request.Brand, ct),
                    p => Results.Created("api/plans", p)))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Staff price a plan in another currency</summary>
public class CurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int planId, CurrencyPriceRequestBody request, MaxioBillingService billing, CancellationToken ct) =>
                await BillingResults.Run(() => billing.SetCurrencyPrice(planId, request.Currency, request.Price, ct)))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Staff set the date a subscriber is next billed</summary>
public class NextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, NextBillingDateRequestBody request, MaxioBillingService billing, CancellationToken ct) =>
                await BillingResults.Run(() => billing.SetNextBillingDate(subscriptionId, request.Date, ct)))
            .WithTags("BillingEndpoints");
    }
}

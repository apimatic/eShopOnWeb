using System.Linq;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>Staff: adds a plan (name, monthly price, catalog brand)</summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (HttpContext http, CreatePlanRequest request, MaxioBillingService billing, IRepository<CatalogBrand> brands) =>
            {
                var all = (await brands.ListAsync()).Select(b => (b.Id, b.Brand)).ToList();
                return await BillingEndpointSupport.Run(http, ct => billing.CreatePlan(request.Name, request.MonthlyPrice, request.Brand, all, ct), 201);
            })
            .Produces<PlanDto>(201).WithTags("BillingEndpoints");
}

/// <summary>Staff: prices a plan in another currency</summary>
public class CreateCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, int planId, CurrencyPriceRequest request, MaxioBillingService billing) =>
                BillingEndpointSupport.Run(http, ct => billing.SetCurrencyPrice(planId, request.Currency, request.Price, ct)))
            .WithTags("BillingEndpoints");
}

/// <summary>Staff: sets the date a subscriber is next billed</summary>
public class SetNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, int subscriptionId, NextBillingDateRequest request, MaxioBillingService billing) =>
                BillingEndpointSupport.Run(http, ct => billing.SetNextBillingDate(subscriptionId, request.NextBillingDate, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

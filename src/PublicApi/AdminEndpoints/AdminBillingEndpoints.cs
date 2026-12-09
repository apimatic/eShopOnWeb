using Microsoft.AspNetCore.Http;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.AdminEndpoints;

/// <summary>Staff: add a plan.</summary>
public class AdminPlanCreateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (CreatePlanRequestBody body, IBillingService billing, CancellationToken ct) =>
                BillingEndpointSupport.Run(() => billing.CreatePlanAsync(body.Name, body.MonthlyPrice, body.Brand, ct), 201))
           .WithTags("AdminEndpoints");
}

/// <summary>Staff: price a plan in another currency.</summary>
public class AdminCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (int planId, CurrencyPriceRequestBody body, IBillingService billing, CancellationToken ct) =>
                BillingEndpointSupport.Run(() => billing.AddCurrencyPriceAsync(planId, body.Currency, body.Price, ct), 201))
           .WithTags("AdminEndpoints");
}

/// <summary>Staff: set the date a subscriber is next billed.</summary>
public class AdminNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (int subscriptionId, NextBillingDateRequestBody body, IBillingService billing, CancellationToken ct) =>
                BillingEndpointSupport.Run(() => billing.SetNextBillingDateAsync(subscriptionId, body.Date, ct)))
           .WithTags("AdminEndpoints");
}

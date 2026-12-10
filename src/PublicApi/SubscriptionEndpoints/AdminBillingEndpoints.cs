using System;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;
using static Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints.MaxioEndpointSupport;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Staff-only billing features (administrator role from the JWT).</summary>
public class AdminBillingEndpoints : IEndpoint
{
    private const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    private const string Jwt = JwtBearerDefaults.AuthenticationScheme;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans", [Authorize(Roles = Admins, AuthenticationSchemes = Jwt)] (CreatePlanRequest request, MaxioGateway maxio) =>
            Answer(async () =>
            {
                if (request.MonthlyPrice is null) return Results.Json(new { error = "monthlyPrice is required." }, statusCode: 400);
                var plan = await maxio.CreatePlan(request.Name ?? "", request.MonthlyPrice.Value, request.Brand ?? "");
                return Results.Json(plan, statusCode: 201);
            })).WithTags("AdminBillingEndpoints");

        app.MapPost("api/admin/plans/{planId:int}/currency-prices", [Authorize(Roles = Admins, AuthenticationSchemes = Jwt)] (int planId, CurrencyPriceRequest request, MaxioGateway maxio) =>
            Answer(async () =>
            {
                if (request.Price is null) return Results.Json(new { error = "price is required." }, statusCode: 400);
                return Results.Ok(await maxio.SetCurrencyPrice(planId, request.Currency ?? "", request.Price.Value));
            })).WithTags("AdminBillingEndpoints");

        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date", [Authorize(Roles = Admins, AuthenticationSchemes = Jwt)] (int subscriptionId, NextBillingDateRequest request, MaxioGateway maxio) =>
            Answer(async () =>
            {
                if (request.Date is null) return Results.Json(new { error = "date is required as YYYY-MM-DD." }, statusCode: 400);
                var (id, date) = await maxio.SetNextBillingDate(subscriptionId, request.Date.Value);
                return Results.Ok(new { subscriptionId = id, nextBillingDate = date.ToString("yyyy-MM-dd") });
            })).WithTags("AdminBillingEndpoints");
    }
}

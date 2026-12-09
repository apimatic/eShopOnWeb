using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.AdminBillingEndpoints;

/// <summary>Staff (administrator role) billing operations.</summary>
public class AdminBillingEndpoints : IEndpoint
{
    private const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    private const string Scheme = JwtBearerDefaults.AuthenticationScheme;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = Admins, AuthenticationSchemes = Scheme)] async (CreatePlanRequest request, BillingService billing, HttpContext ctx) =>
            {
                var plan = await billing.CreatePlan(request.Name, request.MonthlyPrice, request.Brand, ctx.RequestAborted);
                return Results.Created("api/plans", plan);
            })
            .Produces<PlanDto>(201).WithTags("AdminBillingEndpoints");

        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = Admins, AuthenticationSchemes = Scheme)] async (int planId, CreateCurrencyPriceRequest request, BillingService billing, HttpContext ctx) =>
                Results.Ok(await billing.SetCurrencyPrice(planId, request.Currency, request.Price, ctx.RequestAborted)))
            .Produces<CurrencyPriceDto>().WithTags("AdminBillingEndpoints");

        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = Admins, AuthenticationSchemes = Scheme)] async (int subscriptionId, SetNextBillingDateRequest request, BillingService billing, HttpContext ctx) =>
                Results.Ok(await billing.SetNextBillingDate(subscriptionId, request.Date, ctx.RequestAborted)))
            .Produces<NextBillingDateDto>().WithTags("AdminBillingEndpoints");
    }
}

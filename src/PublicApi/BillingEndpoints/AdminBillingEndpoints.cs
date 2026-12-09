using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>Staff-only billing features (administrator role).</summary>
public class AdminBillingEndpoints : IEndpoint
{
    private const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    private const string Jwt = JwtBearerDefaults.AuthenticationScheme;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = Admin, AuthenticationSchemes = Jwt)] async (CreatePlanRequest request, BillingService billing, CancellationToken ct) =>
            {
                var plan = await billing.CreatePlan(request.Name, request.MonthlyPrice, request.Brand, ct);
                return Results.Created($"api/plans", plan);
            })
            .Produces<CreatedPlanDto>(201).WithTags("BillingEndpoints");

        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = Admin, AuthenticationSchemes = Jwt)] async (int planId, CurrencyPriceRequest request, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.SetCurrencyPrice(planId, request.Currency, request.Price, ct)))
            .Produces<CurrencyPriceDto>().WithTags("BillingEndpoints");

        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = Admin, AuthenticationSchemes = Jwt)] async (int subscriptionId, NextBillingDateRequest request, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.SetNextBillingDate(subscriptionId, request.Date, ct)))
            .Produces<NextBillingDto>().WithTags("BillingEndpoints");
    }
}

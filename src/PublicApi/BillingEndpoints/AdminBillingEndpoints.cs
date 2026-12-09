using System;
using System.Globalization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>Staff endpoints, for the Administrators role.</summary>
public class AdminBillingEndpoints : IEndpoint
{
    private const string ROLE = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    private const string SCHEME = JwtBearerDefaults.AuthenticationScheme;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = ROLE, AuthenticationSchemes = SCHEME)] async (CreatePlanRequest request, HttpContext ctx, AdminBillingService admin) =>
                await BillingEndpointBase.Run(ctx, async ct =>
                {
                    var plan = await admin.CreatePlanAsync(request.Name, request.MonthlyPrice, request.BrandId, ct);
                    return Results.Created("api/plans", plan);
                }))
            .Produces<CreatedPlanDto>(StatusCodes.Status201Created)
            .WithTags("BillingEndpoints");

        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = ROLE, AuthenticationSchemes = SCHEME)] async (int planId, CurrencyPriceRequest request, HttpContext ctx, AdminBillingService admin) =>
                await BillingEndpointBase.Run(ctx, async ct =>
                    Results.Ok(await admin.SetCurrencyPriceAsync(planId, request.Currency, request.Price, ct))))
            .Produces<CurrencyPriceDto>()
            .WithTags("BillingEndpoints");

        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = ROLE, AuthenticationSchemes = SCHEME)] async (int subscriptionId, NextBillingDateRequest request, HttpContext ctx, AdminBillingService admin) =>
                await BillingEndpointBase.Run(ctx, async ct =>
                {
                    DateOnly? date = DateOnly.TryParseExact(request.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
                    return Results.Ok(await admin.SetNextBillingDateAsync(subscriptionId, date, ct));
                }))
            .Produces<NextBillingDto>()
            .WithTags("BillingEndpoints");
    }
}

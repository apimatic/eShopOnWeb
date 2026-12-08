using System;
using System.Globalization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;
using static Microsoft.eShopWeb.PublicApi.BillingEndpoints.BillingEndpointSupport;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, string? Brand);

public record CurrencyPriceRequest(string? Currency, decimal? Price);

public record NextBillingDateRequest(string? Date);

/// <summary>Staff endpoints: administrators only.</summary>
public class AdminBillingEndpoints : IEndpoint
{
    private const string Tag = "BillingEndpoints";

    public void AddRoute(IEndpointRouteBuilder app)
    {
        const string scheme = JwtBearerDefaults.AuthenticationScheme;
        const string admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

        app.MapPost("api/admin/plans",
            [Authorize(Roles = admin, AuthenticationSchemes = scheme)] async (CreatePlanRequest request, IMaxioBilling billing) =>
            {
                if (request.MonthlyPrice is null) return Reason(400, "A monthly price is required.");
                return await RunAsync(() => billing.CreatePlanAsync(request.Name ?? "", request.MonthlyPrice.Value, request.Brand ?? ""), 201);
            })
            .Produces<PlanDto>(201).WithTags(Tag);

        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = admin, AuthenticationSchemes = scheme)] async (int planId, CurrencyPriceRequest request, IMaxioBilling billing) =>
            {
                if (request.Price is null) return Reason(400, "A price is required.");
                return await RunAsync(() => billing.SetCurrencyPriceAsync(planId, request.Currency ?? "", request.Price.Value));
            })
            .Produces<CurrencyPriceDto>().WithTags(Tag);

        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = admin, AuthenticationSchemes = scheme)] async (int subscriptionId, NextBillingDateRequest request, IMaxioBilling billing) =>
            {
                if (!DateOnly.TryParseExact(request.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                    return Reason(400, "The 'date' is required and must be YYYY-MM-DD.");
                return await RunAsync(() => billing.SetNextBillingDateAsync(subscriptionId, day));
            })
            .Produces<SubscriptionDto>().WithTags(Tag);
    }
}

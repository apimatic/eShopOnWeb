using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PlanEndpoints;

public class CreatePlanRequest : BaseRequest
{
    public string? Name { get; set; }
    public decimal? MonthlyPrice { get; set; }
    public string? Brand { get; set; }
}

public class CurrencyPriceRequest : BaseRequest
{
    public string? Currency { get; set; }
    public decimal? Price { get; set; }
}

public class NextBillingDateRequest : BaseRequest
{
    public string? Date { get; set; }
}

/// <summary>Staff (administrator role) billing endpoints.</summary>
public class AdminBillingEndpoints : IEndpoint
{
    private const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    private const string Scheme = JwtBearerDefaults.AuthenticationScheme;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = Admin, AuthenticationSchemes = Scheme)] (CreatePlanRequest request, MaxioService maxio,
                IRepository<CatalogBrand> brands, CancellationToken ct) =>
                MaxioEndpointSupport.Execute(async () =>
                {
                    if (request?.MonthlyPrice is null) return MaxioEndpointSupport.Refuse(400, "A monthly price is required.");
                    var catalog = (await brands.ListAsync(ct)).Select(b => b.Brand).ToList();
                    var plan = await maxio.CreatePlan(request.Name, request.MonthlyPrice.Value, request.Brand, catalog, ct);
                    return Results.Created("api/plans", plan);
                }))
            .Produces<PlanDto>(201).WithTags("PlanEndpoints");

        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = Admin, AuthenticationSchemes = Scheme)] (int planId, CurrencyPriceRequest request, MaxioService maxio, CancellationToken ct) =>
                MaxioEndpointSupport.Execute(async () =>
                {
                    if (request?.Price is null) return MaxioEndpointSupport.Refuse(400, "A price is required.");
                    return Results.Ok(await maxio.SetCurrencyPrice(planId, request.Currency, request.Price.Value, ct));
                }))
            .Produces<CurrencyPriceDto>().WithTags("PlanEndpoints");

        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
            [Authorize(Roles = Admin, AuthenticationSchemes = Scheme)] (int subscriptionId, NextBillingDateRequest request, MaxioService maxio, CancellationToken ct) =>
                MaxioEndpointSupport.Execute(async () =>
                {
                    if (!DateOnly.TryParseExact(request?.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                        return MaxioEndpointSupport.Refuse(400, "'date' must be a calendar date, YYYY-MM-DD.");
                    return Results.Ok(await maxio.SetNextBillingDate(subscriptionId, date, ct));
                }))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");
    }
}

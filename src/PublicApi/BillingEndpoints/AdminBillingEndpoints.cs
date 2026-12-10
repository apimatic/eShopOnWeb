using System.Threading;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;
using static Microsoft.eShopWeb.PublicApi.BillingEndpoints.BillingEndpointSupport;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public class CreatePlanRequest
{
    public string? Name { get; set; }
    public decimal? MonthlyPrice { get; set; }
    public int? BrandId { get; set; }
}

public class CurrencyPriceRequest
{
    public string? Currency { get; set; }
    public decimal? Price { get; set; }
}

public class NextBillingDateRequest
{
    /// <summary>YYYY-MM-DD</summary>
    public string? Date { get; set; }
}

public class NextBillingDateResponse
{
    public int SubscriptionId { get; set; }
    public string Date { get; set; } = string.Empty;
}

/// <summary>Staff: adds a plan for a catalog brand</summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = Administrators, AuthenticationSchemes = ShopperScheme)] async (CreatePlanRequest request, MaxioGateway gateway, CancellationToken ct) =>
                await RunAsync(async () =>
                {
                    var plan = await gateway.CreatePlanAsync(request.Name, request.MonthlyPrice, request.BrandId, ct);
                    return Results.Created("api/plans", plan);
                }))
            .Produces<PlanDto>(StatusCodes.Status201Created)
            .WithTags("BillingAdminEndpoints");
    }
}

/// <summary>Staff: prices a plan in another currency</summary>
public class AddCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = Administrators, AuthenticationSchemes = ShopperScheme)] async (int planId, CurrencyPriceRequest request, MaxioGateway gateway, CancellationToken ct) =>
                await RunAsync(async () =>
                    Results.Created($"api/admin/plans/{planId}/currency-prices", await gateway.AddCurrencyPriceAsync(planId, request.Currency, request.Price, ct))))
            .Produces<CurrencyPriceDto>(StatusCodes.Status201Created)
            .WithTags("BillingAdminEndpoints");
    }
}

/// <summary>Staff: sets the date a subscriber is next billed</summary>
public class SetNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
            [Authorize(Roles = Administrators, AuthenticationSchemes = ShopperScheme)] async (int subscriptionId, NextBillingDateRequest request, MaxioGateway gateway, CancellationToken ct) =>
                await RunAsync(async () =>
                {
                    if (!TryParseDate(request.Date, out var day)) return Error(400, "date must be a calendar date in the form YYYY-MM-DD.");
                    await gateway.SetNextBillingDateAsync(subscriptionId, day, ct);
                    return Results.Ok(new NextBillingDateResponse { SubscriptionId = subscriptionId, Date = request.Date! });
                }))
            .Produces<NextBillingDateResponse>()
            .WithTags("BillingAdminEndpoints");
    }
}

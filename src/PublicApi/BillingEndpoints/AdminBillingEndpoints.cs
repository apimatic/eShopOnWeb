using System.Threading;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public class CreatePlanRequest
{
    public string? Name { get; set; }
    public decimal? Price { get; set; }
    /// <summary>Name of a catalog brand (or use CatalogBrandId).</summary>
    public string? Brand { get; set; }
    public int? CatalogBrandId { get; set; }
}

public class CurrencyPriceRequest
{
    public string? Currency { get; set; }
    public decimal? Price { get; set; }
}

public class NextBillingDateRequest
{
    /// <summary>yyyy-MM-dd</summary>
    public string? Date { get; set; }
}

public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = BillingHttp.Scheme)]
            async (CreatePlanRequest request, MaxioBillingService svc, CancellationToken ct) =>
            {
                var plan = await svc.CreatePlan(request.Name, request.Price, request.CatalogBrandId, request.Brand, ct);
                return Results.Created("api/plans", plan);
            }).Produces<PlanDto>(201).WithTags("BillingEndpoints");
    }
}

public class PlanCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = BillingHttp.Scheme)]
            async (string planId, CurrencyPriceRequest request, MaxioBillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.SetCurrencyPrice(BillingHttp.Id(planId), request.Currency, request.Price, ct)))
            .Produces<CurrencyPriceDto>().WithTags("BillingEndpoints");
    }
}

public class NextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = BillingHttp.Scheme)]
            async (string subscriptionId, NextBillingDateRequest request, MaxioBillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.SetNextBillingDate(BillingHttp.Id(subscriptionId), request.Date, ct)))
            .Produces<NextBillingDto>().WithTags("BillingEndpoints");
    }
}

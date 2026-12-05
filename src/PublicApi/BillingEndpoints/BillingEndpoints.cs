using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public class PlanRequest
{
    public string? Name { get; set; }
    public decimal? Price { get; set; }
    public JsonElement Brand { get; set; }
}

public class PlanHandleRequest { public string? PlanHandle { get; set; } }
public class CurrencyPriceRequest { public string? Currency { get; set; } public decimal? Price { get; set; } }
public class NextBillingDateRequest { public string? Date { get; set; } }

internal static class Auth
{
    public const string SCHEME = JwtBearerDefaults.AuthenticationScheme;
    public const string ADMIN = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
}

/// <summary>Lists the plans a shopper can subscribe to.</summary>
public class PlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = Auth.SCHEME)] (HttpContext http, BillingService svc) =>
                svc.RunAsync(http, ct => svc.GetPlans(ct)))
            .WithTags("BillingEndpoints");
}

public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = Auth.SCHEME)] (PlanHandleRequest request, HttpContext http, BillingService svc) =>
                svc.RunAsync(http, ct => svc.Subscribe(BillingService.Caller(http.User), request?.PlanHandle, ct), 201))
            .WithTags("BillingEndpoints");
}

public class SubscriptionGetEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = Auth.SCHEME)] (int subscriptionId, HttpContext http, BillingService svc) =>
                svc.RunAsync(http, ct => svc.GetSubscription(BillingService.Caller(http.User), subscriptionId, ct)))
            .WithTags("BillingEndpoints");
}

public class SubscriptionActionEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = Auth.SCHEME)] (int subscriptionId, HttpContext http, BillingService svc) =>
                svc.RunAsync(http, ct => svc.Pause(BillingService.Caller(http.User), subscriptionId, ct)))
            .WithTags("BillingEndpoints");
        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = Auth.SCHEME)] (int subscriptionId, HttpContext http, BillingService svc) =>
                svc.RunAsync(http, ct => svc.Resume(BillingService.Caller(http.User), subscriptionId, ct)))
            .WithTags("BillingEndpoints");
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = Auth.SCHEME)] (int subscriptionId, HttpContext http, BillingService svc) =>
                svc.RunAsync(http, ct => svc.Cancel(BillingService.Caller(http.User), subscriptionId, ct)))
            .WithTags("BillingEndpoints");
        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = Auth.SCHEME)] (int subscriptionId, HttpContext http, BillingService svc) =>
                svc.RunAsync(http, ct => svc.Restart(BillingService.Caller(http.User), subscriptionId, ct)))
            .WithTags("BillingEndpoints");
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = Auth.SCHEME)] (int subscriptionId, PlanHandleRequest request, HttpContext http, BillingService svc) =>
                svc.RunAsync(http, ct => svc.Switch(BillingService.Caller(http.User), subscriptionId, request?.PlanHandle, ct)))
            .WithTags("BillingEndpoints");
    }
}

public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = Auth.SCHEME)] (int subscriptionId, string? date, HttpContext http, BillingService svc) =>
                svc.RunAsync(http, ct => svc.Usage(BillingService.Caller(http.User), subscriptionId, date, ct)))
            .WithTags("BillingEndpoints");
}

public class AdminBillingEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = Auth.ADMIN, AuthenticationSchemes = Auth.SCHEME)] (PlanRequest request, HttpContext http, BillingService svc) =>
                svc.RunAsync(http, ct => svc.CreatePlan(request?.Name, request?.Price, request?.Brand ?? default, ct), 201))
            .WithTags("BillingEndpoints");
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = Auth.ADMIN, AuthenticationSchemes = Auth.SCHEME)] (int planId, CurrencyPriceRequest request, HttpContext http, BillingService svc) =>
                svc.RunAsync(http, ct => svc.AddCurrencyPrice(planId, request?.Currency, request?.Price, ct), 201))
            .WithTags("BillingEndpoints");
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = Auth.ADMIN, AuthenticationSchemes = Auth.SCHEME)] (int subscriptionId, NextBillingDateRequest request, HttpContext http, BillingService svc) =>
                svc.RunAsync(http, ct => svc.SetNextBillingDate(subscriptionId, request?.Date, ct)))
            .WithTags("BillingEndpoints");
    }
}

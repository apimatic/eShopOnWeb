using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record SubscribeRequest(string? PlanHandle);
public record SwitchRequest(string? PlanHandle);
public record CreatePlanRequest(string? Name, decimal? Price, string? Brand, int? BrandId);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? Date);

internal static class Caller
{
    /// <summary>The shopper's identity comes from the JWT, never from the request body.</summary>
    public static string? Name(ClaimsPrincipal user) => user.FindFirstValue(ClaimTypes.Name) ?? user.Identity?.Name;
}

// ------------------------------------------------------------------ shopper endpoints

public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (BillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.ListPlans(ct)))
           .WithTags("BillingEndpoints");
}

public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (SubscribeRequest request, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
            {
                var s = await svc.Subscribe(Caller.Name(user), request.PlanHandle, ct);
                return Results.Created($"api/subscriptions/{s.Id}", s);
            })
           .WithTags("BillingEndpoints");
}

public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.GetSubscription(Caller.Name(user), subscriptionId, ct)))
           .WithTags("BillingEndpoints");
}

public class PauseSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.Pause(Caller.Name(user), subscriptionId, ct)))
           .WithTags("BillingEndpoints");
}

public class ResumeSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.Resume(Caller.Name(user), subscriptionId, ct)))
           .WithTags("BillingEndpoints");
}

public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.Cancel(Caller.Name(user), subscriptionId, ct)))
           .WithTags("BillingEndpoints");
}

public class RestartSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.Restart(Caller.Name(user), subscriptionId, ct)))
           .WithTags("BillingEndpoints");
}

public class SwitchSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, SwitchRequest request, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.Switch(Caller.Name(user), subscriptionId, request.PlanHandle, ct)))
           .WithTags("BillingEndpoints");
}

public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, string? date, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.UsageForDay(Caller.Name(user), subscriptionId, date, ct)))
           .WithTags("BillingEndpoints");
}

// ------------------------------------------------------------------ staff endpoints

public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (CreatePlanRequest request, BillingService svc, CancellationToken ct) =>
            {
                var plan = await svc.CreatePlan(request.Name, request.Price, request.Brand, request.BrandId, ct);
                return Results.Created($"api/plans", plan);
            })
           .WithTags("BillingEndpoints");
}

public class AddCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int planId, CurrencyPriceRequest request, BillingService svc, CancellationToken ct) =>
                Results.Created($"api/admin/plans/{planId}/currency-prices", await svc.AddCurrencyPrice(planId, request.Currency, request.Price, ct)))
           .WithTags("BillingEndpoints");
}

public class SetNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, NextBillingDateRequest request, BillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.SetNextBillingDate(subscriptionId, request.Date, ct)))
           .WithTags("BillingEndpoints");
}

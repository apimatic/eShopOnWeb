using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public record SubscribeRequest(string? PlanHandle);
public record SwitchPlanRequest(string? PlanHandle);
public record CreatePlanRequest(string? Name, decimal MonthlyPrice, int CatalogBrandId);
public record CurrencyPriceRequest(string? Currency, decimal Price);
public record NextBillingDateRequest(string? Date);

internal static class Caller
{
    /// <summary>The shopper's identity always comes from the JWT, never from the request.</summary>
    public static string Name(ClaimsPrincipal user) =>
        user.FindFirst(ClaimTypes.Name)?.Value ?? user.Identity?.Name
        ?? throw new BillingException(401, "The token carries no user name.");
}

internal static class Auth
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
}

/// <summary>GET /api/plans</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = Auth.Scheme)] async (PlanCatalog plans, HttpContext http) =>
            {
                using var cts = MaxioCall.Deadline(http.RequestAborted);
                var listing = await plans.ListAsync(cts.Token);
                return Results.Ok(new { plans = listing.Plans, truncated = listing.Truncated });
            })
            .WithTags("BillingEndpoints");
    }
}

/// <summary>POST /api/subscriptions</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = Auth.Scheme)] async (SubscribeRequest request, SubscriptionService svc, ClaimsPrincipal user, HttpContext http) =>
            {
                using var cts = MaxioCall.Deadline(http.RequestAborted);
                var dto = await svc.SubscribeAsync(Caller.Name(user), request?.PlanHandle, cts.Token);
                return Results.Created($"api/subscriptions/{dto.SubscriptionId}", dto);
            })
            .WithTags("BillingEndpoints");
    }
}

/// <summary>GET /api/subscriptions/{subscriptionId}</summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = Auth.Scheme)] async (int subscriptionId, SubscriptionService svc, ClaimsPrincipal user, HttpContext http) =>
            {
                using var cts = MaxioCall.Deadline(http.RequestAborted);
                return Results.Ok(await svc.GetAsync(Caller.Name(user), subscriptionId, cts.Token));
            })
            .WithTags("BillingEndpoints");
    }
}

/// <summary>POST /api/subscriptions/{subscriptionId}/pause|resume|cancel|restart</summary>
public class SubscriptionStateEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        Map(app, "pause", (s, who, id, ct) => s.PauseAsync(who, id, ct));
        Map(app, "resume", (s, who, id, ct) => s.ResumeAsync(who, id, ct));
        Map(app, "cancel", (s, who, id, ct) => s.CancelAsync(who, id, ct));
        Map(app, "restart", (s, who, id, ct) => s.RestartAsync(who, id, ct));
    }

    private static void Map(IEndpointRouteBuilder app, string action,
        System.Func<SubscriptionService, string, int, CancellationToken, Task<SubscriptionDto>> run)
    {
        app.MapPost($"api/subscriptions/{{subscriptionId:int}}/{action}",
            [Authorize(AuthenticationSchemes = Auth.Scheme)] async (int subscriptionId, SubscriptionService svc, ClaimsPrincipal user, HttpContext http) =>
            {
                using var cts = MaxioCall.Deadline(http.RequestAborted);
                return Results.Ok(await run(svc, Caller.Name(user), subscriptionId, cts.Token));
            })
            .WithTags("BillingEndpoints");
    }
}

/// <summary>POST /api/subscriptions/{subscriptionId}/switch</summary>
public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = Auth.Scheme)] async (int subscriptionId, SwitchPlanRequest request, SubscriptionService svc, ClaimsPrincipal user, HttpContext http) =>
            {
                using var cts = MaxioCall.Deadline(http.RequestAborted);
                return Results.Ok(await svc.SwitchAsync(Caller.Name(user), subscriptionId, request?.PlanHandle, cts.Token));
            })
            .WithTags("BillingEndpoints");
    }
}

/// <summary>GET /api/subscriptions/{subscriptionId}/usage?date=YYYY-MM-DD</summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = Auth.Scheme)] async (int subscriptionId, string? date, SubscriptionService svc, ClaimsPrincipal user, HttpContext http) =>
            {
                using var cts = MaxioCall.Deadline(http.RequestAborted);
                return Results.Ok(await svc.UsageAsync(Caller.Name(user), subscriptionId, date, cts.Token));
            })
            .WithTags("BillingEndpoints");
    }
}

/// <summary>POST /api/admin/plans</summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = Auth.Admin, AuthenticationSchemes = Auth.Scheme)] async (CreatePlanRequest request, AdminPlanService svc, HttpContext http) =>
            {
                using var cts = MaxioCall.Deadline(http.RequestAborted);
                var plan = await svc.CreatePlanAsync(request?.Name, request?.MonthlyPrice ?? 0, request?.CatalogBrandId ?? 0, cts.Token);
                return Results.Created($"api/plans", plan);
            })
            .WithTags("BillingEndpoints");
    }
}

/// <summary>POST /api/admin/plans/{planId}/currency-prices</summary>
public class CreateCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = Auth.Admin, AuthenticationSchemes = Auth.Scheme)] async (int planId, CurrencyPriceRequest request, AdminPlanService svc, HttpContext http) =>
            {
                using var cts = MaxioCall.Deadline(http.RequestAborted);
                var dto = await svc.AddCurrencyPriceAsync(planId, request?.Currency, request?.Price ?? 0, cts.Token);
                return Results.Created($"api/admin/plans/{planId}/currency-prices", dto);
            })
            .WithTags("BillingEndpoints");
    }
}

/// <summary>PUT /api/admin/subscriptions/{subscriptionId}/next-billing-date</summary>
public class SetNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = Auth.Admin, AuthenticationSchemes = Auth.Scheme)] async (int subscriptionId, NextBillingDateRequest request, SubscriptionService svc, HttpContext http) =>
            {
                using var cts = MaxioCall.Deadline(http.RequestAborted);
                return Results.Ok(await svc.SetNextBillingDateAsync(subscriptionId, request?.Date, cts.Token));
            })
            .WithTags("BillingEndpoints");
    }
}

using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record SubscribeRequest(string? PlanHandle);

public record SwitchPlanRequest(string? PlanHandle);

public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, string? Brand, int? BrandId);

public record CurrencyPriceRequest(string? Currency, decimal? Price);

public record NextBillingDateRequest(string? Date);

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
            [Authorize(AuthenticationSchemes = Auth.Scheme)] (HttpContext http, BillingRunner runner, BillingService billing) =>
                runner.RunAsync(http, "ListPlans", async ct =>
                {
                    var list = await billing.ListPlans(ct);
                    return Results.Ok(new { plans = list.Plans, truncated = list.Truncated });
                }))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>POST /api/subscriptions</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = Auth.Scheme)] (SubscribeRequest request, HttpContext http, ClaimsPrincipal user, BillingRunner runner, BillingService billing) =>
                runner.RunAsync(http, "Subscribe", async ct =>
                {
                    var sub = await billing.Subscribe(BillingRunner.UserName(user), request.PlanHandle, ct);
                    return Results.Created($"api/subscriptions/{sub.Id}", sub);
                }))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>GET /api/subscriptions/{subscriptionId}</summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = Auth.Scheme)] (int subscriptionId, HttpContext http, ClaimsPrincipal user, BillingRunner runner, BillingService billing) =>
                runner.RunAsync(http, "GetSubscription", async ct =>
                    Results.Ok(await billing.Get(BillingRunner.UserName(user), subscriptionId, ct))))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>POST /api/subscriptions/{subscriptionId}/pause and /resume</summary>
public class PauseResumeEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = Auth.Scheme)] (int subscriptionId, HttpContext http, ClaimsPrincipal user, BillingRunner runner, BillingService billing) =>
                runner.RunAsync(http, "PauseSubscription", async ct =>
                    Results.Ok(await billing.Pause(BillingRunner.UserName(user), subscriptionId, ct))))
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = Auth.Scheme)] (int subscriptionId, HttpContext http, ClaimsPrincipal user, BillingRunner runner, BillingService billing) =>
                runner.RunAsync(http, "ResumeSubscription", async ct =>
                    Results.Ok(await billing.Resume(BillingRunner.UserName(user), subscriptionId, ct))))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>POST /api/subscriptions/{subscriptionId}/cancel and /restart</summary>
public class CancelRestartEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = Auth.Scheme)] (int subscriptionId, HttpContext http, ClaimsPrincipal user, BillingRunner runner, BillingService billing) =>
                runner.RunAsync(http, "CancelSubscription", async ct =>
                    Results.Ok(await billing.Cancel(BillingRunner.UserName(user), subscriptionId, ct))))
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = Auth.Scheme)] (int subscriptionId, HttpContext http, ClaimsPrincipal user, BillingRunner runner, BillingService billing) =>
                runner.RunAsync(http, "RestartSubscription", async ct =>
                    Results.Ok(await billing.Restart(BillingRunner.UserName(user), subscriptionId, ct))))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>POST /api/subscriptions/{subscriptionId}/switch</summary>
public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = Auth.Scheme)] (int subscriptionId, SwitchPlanRequest request, HttpContext http, ClaimsPrincipal user, BillingRunner runner, BillingService billing) =>
                runner.RunAsync(http, "SwitchPlan", async ct =>
                    Results.Ok(await billing.Switch(BillingRunner.UserName(user), subscriptionId, request.PlanHandle, ct))))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>GET /api/subscriptions/{subscriptionId}/usage?date=YYYY-MM-DD</summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = Auth.Scheme)] (int subscriptionId, string? date, HttpContext http, ClaimsPrincipal user, BillingRunner runner, BillingService billing) =>
                runner.RunAsync(http, "SubscriptionUsage", async ct =>
                    Results.Ok(await billing.Usage(BillingRunner.UserName(user), subscriptionId, date, ct))))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>POST /api/admin/plans</summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = Auth.Admin, AuthenticationSchemes = Auth.Scheme)] (CreatePlanRequest request, HttpContext http, BillingRunner runner, BillingService billing) =>
                runner.RunAsync(http, "CreatePlan", async ct =>
                {
                    var plan = await billing.CreatePlan(request.Name, request.MonthlyPrice, request.BrandId, request.Brand, ct);
                    return Results.Created($"api/admin/plans/{plan.Id}", plan);
                }))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>POST /api/admin/plans/{planId}/currency-prices</summary>
public class CurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = Auth.Admin, AuthenticationSchemes = Auth.Scheme)] (int planId, CurrencyPriceRequest request, HttpContext http, BillingRunner runner, BillingService billing) =>
                runner.RunAsync(http, "AddCurrencyPrice", async ct =>
                    Results.Ok(await billing.AddCurrencyPrice(planId, request.Currency, request.Price, ct))))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>PUT /api/admin/subscriptions/{subscriptionId}/next-billing-date</summary>
public class NextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = Auth.Admin, AuthenticationSchemes = Auth.Scheme)] (int subscriptionId, NextBillingDateRequest request, HttpContext http, BillingRunner runner, BillingService billing) =>
                runner.RunAsync(http, "SetNextBillingDate", async ct =>
                    Results.Ok(await billing.SetNextBillingDate(subscriptionId, request.Date, ct))))
            .WithTags("BillingEndpoints");
    }
}

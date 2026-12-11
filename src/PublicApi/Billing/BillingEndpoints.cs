using System;
using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;
using Admin = BlazorShared.Authorization.Constants.Roles;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record SubscribeRequest(string? PlanHandle);
public record SwitchPlanRequest(string? PlanHandle);
public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, int? BrandId);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? Date);

internal static class Auth
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public static string UserName(ClaimsPrincipal user) =>
        user.Identity?.Name ?? throw new BillingException(401, "The token carries no user name.");
}

/// <summary>GET /api/plans</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = Auth.Scheme)] (MaxioBillingService billing, ILogger<ListPlansEndpoint> log) =>
                BillingResults.Run(log, async ct =>
                {
                    var (plans, truncated) = await billing.ListPlans(ct);
                    return Results.Ok(new { plans, truncated });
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
            [Authorize(AuthenticationSchemes = Auth.Scheme)] (SubscribeRequest request, ClaimsPrincipal user, MaxioBillingService billing, ILogger<SubscribeEndpoint> log) =>
                BillingResults.Run(log, async ct =>
                {
                    var sub = await billing.Subscribe(Auth.UserName(user), request.PlanHandle, ct);
                    return Results.Created($"api/subscriptions/{sub.SubscriptionId}", sub);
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
            [Authorize(AuthenticationSchemes = Auth.Scheme)] (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, ILogger<GetSubscriptionEndpoint> log) =>
                BillingResults.Run(log, async ct => Results.Ok(await billing.GetSubscription(Auth.UserName(user), subscriptionId, ct))))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>POST /api/subscriptions/{subscriptionId}/pause</summary>
public class PauseSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = Auth.Scheme)] (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, ILogger<PauseSubscriptionEndpoint> log) =>
                BillingResults.Run(log, async ct => Results.Ok(await billing.Pause(Auth.UserName(user), subscriptionId, ct))))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>POST /api/subscriptions/{subscriptionId}/resume</summary>
public class ResumeSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = Auth.Scheme)] (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, ILogger<ResumeSubscriptionEndpoint> log) =>
                BillingResults.Run(log, async ct => Results.Ok(await billing.Resume(Auth.UserName(user), subscriptionId, ct))))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>POST /api/subscriptions/{subscriptionId}/cancel</summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = Auth.Scheme)] (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, ILogger<CancelSubscriptionEndpoint> log) =>
                BillingResults.Run(log, async ct => Results.Ok(await billing.Cancel(Auth.UserName(user), subscriptionId, ct))))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>POST /api/subscriptions/{subscriptionId}/restart</summary>
public class RestartSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = Auth.Scheme)] (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, ILogger<RestartSubscriptionEndpoint> log) =>
                BillingResults.Run(log, async ct => Results.Ok(await billing.Restart(Auth.UserName(user), subscriptionId, ct))))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>POST /api/subscriptions/{subscriptionId}/switch</summary>
public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = Auth.Scheme)] (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, MaxioBillingService billing, ILogger<SwitchPlanEndpoint> log) =>
                BillingResults.Run(log, async ct => Results.Ok(await billing.Switch(Auth.UserName(user), subscriptionId, request.PlanHandle, ct))))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>GET /api/subscriptions/{subscriptionId}/usage?date=YYYY-MM-DD</summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = Auth.Scheme)] (int subscriptionId, string? date, ClaimsPrincipal user, MaxioBillingService billing, ILogger<SubscriptionUsageEndpoint> log) =>
                BillingResults.Run(log, async ct =>
                {
                    if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                        throw BillingException.BadRequest("date is required and must be a real calendar date formatted yyyy-MM-dd.");
                    return Results.Ok(await billing.UsageForDay(Auth.UserName(user), subscriptionId, day, ct));
                }))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>POST /api/admin/plans</summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = Admin.ADMINISTRATORS, AuthenticationSchemes = Auth.Scheme)] (CreatePlanRequest request, MaxioBillingService billing, ILogger<CreatePlanEndpoint> log) =>
                BillingResults.Run(log, async ct =>
                {
                    var (plan, created) = await billing.CreatePlan(request.Name, request.MonthlyPrice, request.BrandId, ct);
                    return Results.Created($"api/admin/plans/{plan.PlanId}", plan);
                }))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>POST /api/admin/plans/{planId}/currency-prices</summary>
public class AddCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = Admin.ADMINISTRATORS, AuthenticationSchemes = Auth.Scheme)] (int planId, CurrencyPriceRequest request, MaxioBillingService billing, ILogger<AddCurrencyPriceEndpoint> log) =>
                BillingResults.Run(log, async ct =>
                {
                    var price = await billing.AddCurrencyPrice(planId, request.Currency, request.Price, ct);
                    return Results.Created($"api/admin/plans/{planId}/currency-prices/{price.Currency}", price);
                }))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>PUT /api/admin/subscriptions/{subscriptionId}/next-billing-date</summary>
public class SetNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = Admin.ADMINISTRATORS, AuthenticationSchemes = Auth.Scheme)] (int subscriptionId, NextBillingDateRequest request, MaxioBillingService billing, ILogger<SetNextBillingDateEndpoint> log) =>
                BillingResults.Run(log, async ct => Results.Ok(await billing.SetNextBillingDate(subscriptionId, request.Date, ct))))
            .WithTags("BillingEndpoints");
    }
}

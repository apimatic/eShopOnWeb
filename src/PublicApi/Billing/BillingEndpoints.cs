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
public record SwitchPlanRequest(string? PlanHandle);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? Date);
public record AddPlanRequest(string? Name, decimal? MonthlyPrice, int? BrandId, string? Brand);

internal static class BillingAuth
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
}

/// <summary>Lists the plans a shopper can subscribe to.</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (MaxioBillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.ListPlansAsync(ct)))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Subscribes the signed-in shopper to a plan, without card details.</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (SubscribeRequest request, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
            {
                var dto = await svc.SubscribeAsync(user, request?.PlanHandle, ct);
                return Results.Created($"api/subscriptions/{dto.SubscriptionId}", dto);
            })
            .WithTags("BillingEndpoints");
    }
}

public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.GetSubscriptionAsync(user, subscriptionId, ct)))
            .WithTags("BillingEndpoints");
    }
}

public class PauseSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.PauseAsync(user, subscriptionId, ct)))
            .WithTags("BillingEndpoints");
    }
}

public class ResumeSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.ResumeAsync(user, subscriptionId, ct)))
            .WithTags("BillingEndpoints");
    }
}

public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.CancelAsync(user, subscriptionId, ct)))
            .WithTags("BillingEndpoints");
    }
}

public class RestartSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.RestartAsync(user, subscriptionId, ct)))
            .WithTags("BillingEndpoints");
    }
}

public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.SwitchAsync(user, subscriptionId, request?.PlanHandle, ct)))
            .WithTags("BillingEndpoints");
    }
}

public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, string? date, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.GetUsageAsync(user, subscriptionId, date, ct)))
            .WithTags("BillingEndpoints");
    }
}

public class AddPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = BillingAuth.Scheme)] async (AddPlanRequest request, MaxioBillingService svc, CancellationToken ct) =>
            {
                var plan = await svc.AddPlanAsync(new BrandPlanInput(request?.Name, request?.MonthlyPrice, request?.BrandId, request?.Brand), ct);
                return Results.Created("api/plans", plan);
            })
            .WithTags("BillingEndpoints");
    }
}

public class SetCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = BillingAuth.Scheme)] async (int planId, CurrencyPriceRequest request, MaxioBillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.SetCurrencyPriceAsync(planId, request?.Currency, request?.Price, ct)))
            .WithTags("BillingEndpoints");
    }
}

public class SetNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, NextBillingDateRequest request, MaxioBillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.SetNextBillingDateAsync(subscriptionId, request?.Date, ct)))
            .WithTags("BillingEndpoints");
    }
}

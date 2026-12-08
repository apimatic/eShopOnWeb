using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal static class BillingEndpointSupport
{
    public const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>Runs a handler and turns a BillingException into a 4xx/5xx answer with a reason.</summary>
    public static async Task<IResult> Run(Func<Task<IResult>> handler)
    {
        try { return await handler(); }
        catch (BillingException b)
        {
            return Results.Problem(detail: b.Message, statusCode: b.Status);
        }
    }

    public static string? UserName(ClaimsPrincipal user) => user.FindFirstValue(ClaimTypes.Name);

    public static IResult Unauthorized() => Results.Problem(detail: "The token carries no user name.", statusCode: 401);
}

/// <summary>GET /api/plans</summary>
public class PlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = BillingEndpointSupport.Scheme)] (MaxioBillingService svc, CancellationToken ct) =>
                BillingEndpointSupport.Run(async () => Results.Ok(await svc.GetPlansAsync(ct))))
            .Produces<PlanDto[]>().WithTags("BillingEndpoints");
    }
}

/// <summary>POST /api/subscriptions</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = BillingEndpointSupport.Scheme)] (SubscribeRequest request, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                BillingEndpointSupport.Run(async () =>
                {
                    var name = BillingEndpointSupport.UserName(user);
                    if (name == null) return BillingEndpointSupport.Unauthorized();
                    var dto = await svc.SubscribeAsync(name, request, ct);
                    return Results.Created($"api/subscriptions/{dto.SubscriptionId}", dto);
                }))
            .Produces<SubscriptionDto>(201).WithTags("BillingEndpoints");
    }
}

/// <summary>GET /api/subscriptions/{id}, usage, and the shopper state changes.</summary>
public class SubscriptionEndpoints : IEndpoint
{
    private static Task<IResult> Shopper(ClaimsPrincipal user, Func<string, Task<IResult>> action) =>
        BillingEndpointSupport.Run(async () =>
        {
            var name = BillingEndpointSupport.UserName(user);
            return name == null ? BillingEndpointSupport.Unauthorized() : await action(name);
        });

    public void AddRoute(IEndpointRouteBuilder app)
    {
        const string S = BillingEndpointSupport.Scheme;

        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = S)] (int subscriptionId, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                Shopper(user, async n => Results.Ok(await svc.GetSubscriptionAsync(n, subscriptionId, ct))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = S)] (int subscriptionId, string? date, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                Shopper(user, async n => Results.Ok(await svc.UsageAsync(n, subscriptionId, date, ct))))
            .Produces<UsageDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = S)] (int subscriptionId, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                Shopper(user, async n => Results.Ok(await svc.PauseAsync(n, subscriptionId, ct))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = S)] (int subscriptionId, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                Shopper(user, async n => Results.Ok(await svc.ResumeAsync(n, subscriptionId, ct))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = S)] (int subscriptionId, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                Shopper(user, async n => Results.Ok(await svc.CancelAsync(n, subscriptionId, ct))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = S)] (int subscriptionId, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                Shopper(user, async n => Results.Ok(await svc.RestartAsync(n, subscriptionId, ct))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = S)] (int subscriptionId, SwitchRequest request, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                Shopper(user, async n => Results.Ok(await svc.SwitchAsync(n, subscriptionId, request, ct))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

/// <summary>Staff routes under /api/admin.</summary>
public class AdminBillingEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        const string A = BillingEndpointSupport.Admins;
        const string S = BillingEndpointSupport.Scheme;

        app.MapPost("api/admin/plans",
            [Authorize(Roles = A, AuthenticationSchemes = S)] (CreatePlanRequest request, MaxioBillingService svc, CancellationToken ct) =>
                BillingEndpointSupport.Run(async () =>
                {
                    var plan = await svc.CreatePlanAsync(request, ct);
                    return Results.Created($"api/plans", plan);
                }))
            .Produces<PlanDto>(201).WithTags("BillingEndpoints");

        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = A, AuthenticationSchemes = S)] (int planId, CurrencyPriceRequest request, MaxioBillingService svc, CancellationToken ct) =>
                BillingEndpointSupport.Run(async () => Results.Created($"api/plans/{planId}", await svc.AddCurrencyPriceAsync(planId, request, ct))))
            .Produces<CurrencyPriceDto>(201).WithTags("BillingEndpoints");

        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = A, AuthenticationSchemes = S)] (int subscriptionId, NextBillingDateRequest request, MaxioBillingService svc, CancellationToken ct) =>
                BillingEndpointSupport.Run(async () => Results.Ok(await svc.SetNextBillingDateAsync(subscriptionId, request, ct))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

internal static class BillingHttp
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    /// <summary>The caller's identity always comes from the JWT.</summary>
    public static string? Username(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.Name) ?? user.Identity?.Name;

    /// <summary>Runs a billing call; requests the app cannot carry out answer 4xx with a reason.</summary>
    public static async Task<IResult> Run(ILogger logger, Func<Task<IResult>> call)
    {
        try
        {
            return await call();
        }
        catch (BillingException e)
        {
            return Results.Json(new { reason = e.Message }, statusCode: e.Status);
        }
        catch (OperationCanceledException)
        {
            return Results.Json(new { reason = "The request took too long; its outcome may be unknown." }, statusCode: 504);
        }
    }

    public static IResult Unauthenticated() =>
        Results.Json(new { reason = "No identity on the token." }, statusCode: 401);
}

/// <summary>Shopper endpoints: plans and subscriptions.</summary>
public class SubscriptionEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = BillingHttp.Scheme)] (MaxioBilling billing, ILogger<SubscriptionEndpoints> log, HttpContext ctx) =>
                BillingHttp.Run(log, async () => Results.Ok(await billing.ListPlans(ctx.RequestAborted))))
            .Produces<PlanListDto>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = BillingHttp.Scheme)] (SubscribeRequest request, MaxioBilling billing, ILogger<SubscriptionEndpoints> log, HttpContext ctx) =>
                Mine(ctx, log, async u =>
                {
                    var dto = await billing.Subscribe(u, request?.PlanHandle, ctx.RequestAborted);
                    return Results.Created($"api/subscriptions/{dto.Id}", dto);
                }))
            .Produces<SubscriptionDto>(201).WithTags("SubscriptionEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = BillingHttp.Scheme)] (int subscriptionId, MaxioBilling billing, ILogger<SubscriptionEndpoints> log, HttpContext ctx) =>
                Mine(ctx, log, async u => Results.Ok(await billing.GetSubscription(u, subscriptionId, ctx.RequestAborted))))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = BillingHttp.Scheme)] (int subscriptionId, MaxioBilling billing, ILogger<SubscriptionEndpoints> log, HttpContext ctx) =>
                Mine(ctx, log, async u => Results.Ok(await billing.Pause(u, subscriptionId, ctx.RequestAborted))))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = BillingHttp.Scheme)] (int subscriptionId, MaxioBilling billing, ILogger<SubscriptionEndpoints> log, HttpContext ctx) =>
                Mine(ctx, log, async u => Results.Ok(await billing.Resume(u, subscriptionId, ctx.RequestAborted))))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = BillingHttp.Scheme)] (int subscriptionId, MaxioBilling billing, ILogger<SubscriptionEndpoints> log, HttpContext ctx) =>
                Mine(ctx, log, async u => Results.Ok(await billing.Cancel(u, subscriptionId, ctx.RequestAborted))))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = BillingHttp.Scheme)] (int subscriptionId, MaxioBilling billing, ILogger<SubscriptionEndpoints> log, HttpContext ctx) =>
                Mine(ctx, log, async u => Results.Ok(await billing.Restart(u, subscriptionId, ctx.RequestAborted))))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = BillingHttp.Scheme)] (int subscriptionId, SwitchRequest request, MaxioBilling billing, ILogger<SubscriptionEndpoints> log, HttpContext ctx) =>
                Mine(ctx, log, async u => Results.Ok(await billing.Switch(u, subscriptionId, request?.PlanHandle, ctx.RequestAborted))))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = BillingHttp.Scheme)] (int subscriptionId, string? date, MaxioBilling billing, ILogger<SubscriptionEndpoints> log, HttpContext ctx) =>
                Mine(ctx, log, async u => Results.Ok(await billing.UsageForDay(u, subscriptionId, date, ctx.RequestAborted))))
            .Produces<UsageDto>().WithTags("SubscriptionEndpoints");
    }

    private static Task<IResult> Mine(HttpContext ctx, ILogger log, Func<string, Task<IResult>> call)
    {
        var user = BillingHttp.Username(ctx.User);
        if (string.IsNullOrWhiteSpace(user)) return Task.FromResult(BillingHttp.Unauthenticated());
        return BillingHttp.Run(log, () => call(user));
    }
}

/// <summary>Staff endpoints (administrators): plans, currency prices and billing dates.</summary>
public class AdminBillingEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BillingHttp.Admins, AuthenticationSchemes = BillingHttp.Scheme)] (CreatePlanRequest request, MaxioBilling billing, ILogger<AdminBillingEndpoints> log, HttpContext ctx) =>
                BillingHttp.Run(log, async () =>
                {
                    var plan = await billing.CreatePlan(request?.Name, request?.MonthlyPrice, request?.Brand, ctx.RequestAborted);
                    return Results.Created($"api/plans", plan);
                }))
            .Produces<PlanDto>(201).WithTags("AdminBillingEndpoints");

        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = BillingHttp.Admins, AuthenticationSchemes = BillingHttp.Scheme)] (int planId, CurrencyPriceRequest request, MaxioBilling billing, ILogger<AdminBillingEndpoints> log, HttpContext ctx) =>
                BillingHttp.Run(log, async () =>
                    Results.Ok(await billing.SetCurrencyPrice(planId, request?.Currency, request?.Price, ctx.RequestAborted))))
            .Produces<CurrencyPriceDto>().WithTags("AdminBillingEndpoints");

        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = BillingHttp.Admins, AuthenticationSchemes = BillingHttp.Scheme)] (int subscriptionId, NextBillingDateRequest request, MaxioBilling billing, ILogger<AdminBillingEndpoints> log, HttpContext ctx) =>
                BillingHttp.Run(log, async () =>
                    Results.Ok(await billing.SetNextBillingDate(subscriptionId, request?.Date, ctx.RequestAborted))))
            .Produces<NextBillingDto>().WithTags("AdminBillingEndpoints");
    }
}

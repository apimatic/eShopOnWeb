using System;
using System.Globalization;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public record SubscribeRequest(string? PlanHandle);
public record SwitchPlanRequest(string? PlanHandle);
public record CreatePlanRequest(string? Name, decimal MonthlyPrice, int BrandId);
public record CurrencyPriceRequest(string? Currency, decimal Price);
public record NextBillingDateRequest(string? Date);

internal static class Billing
{
    public const string ADMIN = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    public const string SCHEME = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>The caller's identity comes from the JWT.</summary>
    public static string? Caller(ClaimsPrincipal user) =>
        user.FindFirst(ClaimTypes.Name)?.Value ?? user.Identity?.Name;

    /// <summary>One boundary: every failure the app can describe becomes a 4xx/5xx with a reason.</summary>
    public static async Task<IResult> Handle(Func<Task<IResult>> body)
    {
        try { return await body(); }
        catch (BillingException ex)
        {
            return Results.Json(new { statusCode = ex.StatusCode, message = ex.Message }, statusCode: ex.StatusCode);
        }
    }

    public static IResult Fail(int status, string message) =>
        Results.Json(new { statusCode = status, message }, statusCode: status);
}

public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = Billing.SCHEME)] async (MaxioBillingService svc, CancellationToken ct) => await HandleAsync(svc, ct))
            .Produces<PlansResponse>().WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(MaxioBillingService svc, CancellationToken ct) =>
        Billing.Handle(async () => Results.Ok(await svc.ListPlans(ct)));
}

public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = Billing.SCHEME)] async (SubscribeRequest request, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                await HandleAsync(request, user, svc, ct))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(SubscribeRequest request, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
        Billing.Handle(async () =>
        {
            var who = Billing.Caller(user) ?? throw new BillingException(401, "Unknown caller.");
            return Results.Ok(await svc.Subscribe(who, request.PlanHandle, ct));
        });
}

public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}",
            [Authorize(AuthenticationSchemes = Billing.SCHEME)] async (int subscriptionId, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                await HandleAsync(subscriptionId, user, svc, ct))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(int id, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
        Billing.Handle(async () =>
        {
            var who = Billing.Caller(user) ?? throw new BillingException(401, "Unknown caller.");
            return Results.Ok(await svc.GetSubscription(who, id, ct));
        });
}

public class SubscriptionActionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        Map(app, "pause", (s, w, id, ct) => s.Pause(w, id, ct));
        Map(app, "resume", (s, w, id, ct) => s.Resume(w, id, ct));
        Map(app, "cancel", (s, w, id, ct) => s.Cancel(w, id, ct));
        Map(app, "restart", (s, w, id, ct) => s.Restart(w, id, ct));
    }

    private static void Map(IEndpointRouteBuilder app, string action,
        Func<MaxioBillingService, string, int, CancellationToken, Task<SubscriptionDto>> run)
    {
        app.MapPost($"api/subscriptions/{{subscriptionId}}/{action}",
            [Authorize(AuthenticationSchemes = Billing.SCHEME)] async (int subscriptionId, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                await Billing.Handle(async () =>
                {
                    var who = Billing.Caller(user) ?? throw new BillingException(401, "Unknown caller.");
                    return Results.Ok(await run(svc, who, subscriptionId, ct));
                }))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = Billing.SCHEME)] async (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                await Billing.Handle(async () =>
                {
                    var who = Billing.Caller(user) ?? throw new BillingException(401, "Unknown caller.");
                    return Results.Ok(await svc.Switch(who, subscriptionId, request.PlanHandle, ct));
                }))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

public class UsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}/usage",
            [Authorize(AuthenticationSchemes = Billing.SCHEME)] async (int subscriptionId, string? date, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                await Billing.Handle(async () =>
                {
                    var who = Billing.Caller(user) ?? throw new BillingException(401, "Unknown caller.");
                    if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                        throw new BillingException(400, "date is required and must look like YYYY-MM-DD.");
                    return Results.Ok(await svc.GetUsage(who, subscriptionId, day, ct));
                }))
            .Produces<UsageResponse>().WithTags("BillingEndpoints");
    }
}

public class AdminBillingEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = Billing.ADMIN, AuthenticationSchemes = Billing.SCHEME)] async (CreatePlanRequest request, MaxioBillingService svc, CancellationToken ct) =>
                await Billing.Handle(async () => Results.Ok(await svc.CreatePlan(request.Name, request.MonthlyPrice, request.BrandId, ct))))
            .Produces<PlanDto>().WithTags("BillingEndpoints");

        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = Billing.ADMIN, AuthenticationSchemes = Billing.SCHEME)] async (int planId, CurrencyPriceRequest request, MaxioBillingService svc, CancellationToken ct) =>
                await Billing.Handle(async () => Results.Ok(await svc.SetCurrencyPrice(planId, request.Currency, request.Price, ct))))
            .WithTags("BillingEndpoints");

        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
            [Authorize(Roles = Billing.ADMIN, AuthenticationSchemes = Billing.SCHEME)] async (int subscriptionId, NextBillingDateRequest request, MaxioBillingService svc, CancellationToken ct) =>
                await Billing.Handle(async () =>
                {
                    if (!DateOnly.TryParseExact(request.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                        throw new BillingException(400, "date is required and must look like YYYY-MM-DD.");
                    return Results.Ok(await svc.SetNextBillingDate(subscriptionId, day, ct));
                }))
            .WithTags("BillingEndpoints");
    }
}

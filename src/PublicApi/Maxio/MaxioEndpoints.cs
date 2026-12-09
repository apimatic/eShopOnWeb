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

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed record SubscribeRequest(string? PlanHandle, string? Handle);
public sealed record SwitchPlanRequest(string? PlanHandle, string? Handle);
public sealed record CreatePlanRequest(string? Name, decimal? Price, decimal? MonthlyPrice, int? BrandId);
public sealed record CurrencyPriceRequest(string? Currency, decimal? Price);
public sealed record NextBillingDateRequest(string? NextBillingDate, string? Date);

internal static class MaxioHttp
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    public const string Tag = "MaxioBillingEndpoints";

    /// <summary>The caller's identity comes from the JWT.</summary>
    public static string? UserName(ClaimsPrincipal user) => user.Identity?.Name;

    /// <summary>Runs a handler; a request the app cannot carry out answers its 4xx/5xx status with a reason.</summary>
    public static async Task<IResult> RunAsync(Func<Task<IResult>> handler)
    {
        try
        {
            return await handler();
        }
        catch (MaxioProblem p)
        {
            return Problem(p.Status, p.Message);
        }
    }

    public static IResult Problem(int status, string message) =>
        Results.Json(new { statusCode = status, message }, statusCode: status);

    public static IResult NoIdentity() => Problem(401, "The token does not identify a user.");
}

/// <summary>Lists the plans a shopper can subscribe to.</summary>
public class PlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = MaxioHttp.Scheme)] (MaxioBilling billing, CancellationToken ct) =>
                MaxioHttp.RunAsync(async () => Results.Ok(await billing.ListPlansAsync(ct))))
            .Produces<PlanListResponse>()
            .WithTags(MaxioHttp.Tag);
    }
}

/// <summary>Subscribes the signed-in shopper to a plan, without card details.</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = MaxioHttp.Scheme)] (SubscribeRequest request, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                MaxioHttp.RunAsync(async () =>
                {
                    var name = MaxioHttp.UserName(user);
                    if (string.IsNullOrWhiteSpace(name)) return MaxioHttp.NoIdentity();
                    var sub = await billing.SubscribeAsync(name, request.PlanHandle ?? request.Handle, ct);
                    return Results.Created($"api/subscriptions/{sub.SubscriptionId}", sub);
                }))
            .Produces<SubscriptionDto>(201)
            .WithTags(MaxioHttp.Tag);
    }
}

/// <summary>One of the shopper's subscriptions, with whether anything is owed on it.</summary>
public class SubscriptionGetEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = MaxioHttp.Scheme)] (int subscriptionId, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                MaxioHttp.RunAsync(async () =>
                {
                    var name = MaxioHttp.UserName(user);
                    if (string.IsNullOrWhiteSpace(name)) return MaxioHttp.NoIdentity();
                    return Results.Ok(await billing.GetSubscriptionAsync(name, subscriptionId, ct));
                }))
            .Produces<SubscriptionDto>()
            .WithTags(MaxioHttp.Tag);
    }
}

/// <summary>Pause, resume, cancel and restart of a shopper's own subscription.</summary>
public class SubscriptionStateEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        Map(app, "pause", (b, n, id, ct) => b.PauseAsync(n, id, ct));
        Map(app, "resume", (b, n, id, ct) => b.ResumeAsync(n, id, ct));
        Map(app, "cancel", (b, n, id, ct) => b.CancelAsync(n, id, ct));
        Map(app, "restart", (b, n, id, ct) => b.RestartAsync(n, id, ct));
    }

    private static void Map(IEndpointRouteBuilder app, string action, Func<MaxioBilling, string, int, CancellationToken, Task<SubscriptionDto>> run)
    {
        app.MapPost($"api/subscriptions/{{subscriptionId:int}}/{action}",
            [Authorize(AuthenticationSchemes = MaxioHttp.Scheme)] (int subscriptionId, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                MaxioHttp.RunAsync(async () =>
                {
                    var name = MaxioHttp.UserName(user);
                    if (string.IsNullOrWhiteSpace(name)) return MaxioHttp.NoIdentity();
                    return Results.Ok(await run(billing, name, subscriptionId, ct));
                }))
            .Produces<SubscriptionDto>()
            .WithTags(MaxioHttp.Tag);
    }
}

/// <summary>Switches a shopper's subscription (cancelled ones included) to another plan.</summary>
public class SubscriptionSwitchEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = MaxioHttp.Scheme)] (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                MaxioHttp.RunAsync(async () =>
                {
                    var name = MaxioHttp.UserName(user);
                    if (string.IsNullOrWhiteSpace(name)) return MaxioHttp.NoIdentity();
                    return Results.Ok(await billing.SwitchAsync(name, subscriptionId, request.PlanHandle ?? request.Handle, ct));
                }))
            .Produces<SubscriptionDto>()
            .WithTags(MaxioHttp.Tag);
    }
}

/// <summary>Metered usage of a subscription on one day.</summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = MaxioHttp.Scheme)] (int subscriptionId, string? date, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                MaxioHttp.RunAsync(async () =>
                {
                    var name = MaxioHttp.UserName(user);
                    if (string.IsNullOrWhiteSpace(name)) return MaxioHttp.NoIdentity();
                    if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                        return MaxioHttp.Problem(400, "The date query parameter is required and must be YYYY-MM-DD.");
                    return Results.Ok(await billing.UsageAsync(name, subscriptionId, day, ct));
                }))
            .Produces<UsageDayDto>()
            .WithTags(MaxioHttp.Tag);
    }
}

/// <summary>Staff: adds a plan with a name, monthly price and catalog brand.</summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = MaxioHttp.Admin, AuthenticationSchemes = MaxioHttp.Scheme)] (CreatePlanRequest request, MaxioBilling billing, CancellationToken ct) =>
                MaxioHttp.RunAsync(async () =>
                {
                    var plan = await billing.CreatePlanAsync(request.Name, request.Price ?? request.MonthlyPrice, request.BrandId, ct);
                    return Results.Created($"api/plans/{plan.PlanId}", plan);
                }))
            .Produces<PlanDto>(201)
            .WithTags(MaxioHttp.Tag);
    }
}

/// <summary>Staff: prices a plan in another currency.</summary>
public class CurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = MaxioHttp.Admin, AuthenticationSchemes = MaxioHttp.Scheme)] (int planId, CurrencyPriceRequest request, MaxioBilling billing, CancellationToken ct) =>
                MaxioHttp.RunAsync(async () =>
                    Results.Created($"api/admin/plans/{planId}/currency-prices", await billing.AddCurrencyPriceAsync(planId, request.Currency, request.Price, ct))))
            .Produces<CurrencyPriceDto>(201)
            .WithTags(MaxioHttp.Tag);
    }
}

/// <summary>Staff: sets the date a subscriber is next billed.</summary>
public class NextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = MaxioHttp.Admin, AuthenticationSchemes = MaxioHttp.Scheme)] (int subscriptionId, NextBillingDateRequest request, MaxioBilling billing, CancellationToken ct) =>
                MaxioHttp.RunAsync(async () =>
                    Results.Ok(await billing.SetNextBillingDateAsync(subscriptionId, request.NextBillingDate ?? request.Date, ct))))
            .Produces<SubscriptionDto>()
            .WithTags(MaxioHttp.Tag);
    }
}

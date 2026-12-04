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

public class SubscribeRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
}

public class CreatePlanRequest : BaseRequest
{
    public string? Name { get; set; }
    public decimal MonthlyPrice { get; set; }
    public int BrandId { get; set; }
}

public class CurrencyPriceRequest : BaseRequest
{
    public string? Currency { get; set; }
    public decimal Price { get; set; }
}

public class NextBillingDateRequest : BaseRequest
{
    public string? NextBillingDate { get; set; }
}

internal static class MaxioEndpointHelpers
{
    public const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>The caller's identity always comes from the JWT.</summary>
    public static string Caller(ClaimsPrincipal user)
    {
        var name = user.FindFirst(ClaimTypes.Name)?.Value ?? user.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name)) throw new MaxioException(401, "The token carries no user name.");
        return name;
    }

    public static DateOnly ParseDate(string? value, string what)
    {
        if (!DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            throw new MaxioException(400, $"{what} must be a real calendar date formatted yyyy-MM-dd.");
        return d;
    }

    public static int Positive(int id, string what)
    {
        if (id <= 0) throw new MaxioException(400, $"{what} must be a positive integer.");
        return id;
    }
}

/// <summary>Lists the plans a shopper can subscribe to.</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = MaxioEndpointHelpers.Scheme)] async (MaxioBilling billing, HttpContext http) =>
            {
                var correlationId = Guid.NewGuid();
                var result = await billing.Bounded(ct => billing.ListPlans(correlationId, ct), http.RequestAborted);
                return Results.Ok(result);
            })
            .Produces<ListPlansResponse>().WithTags("MaxioEndpoints");
    }
}

public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = MaxioEndpointHelpers.Scheme)] async (SubscribeRequest request, ClaimsPrincipal user, MaxioBilling billing, HttpContext http) =>
            {
                var caller = MaxioEndpointHelpers.Caller(user);
                var dto = await billing.Bounded(ct => billing.Subscribe(caller, request?.PlanHandle, ct), http.RequestAborted);
                return Results.Created($"api/subscriptions/{dto.Id}", dto);
            })
            .Produces<SubscriptionDto>(201).WithTags("MaxioEndpoints");
    }
}

public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}",
            [Authorize(AuthenticationSchemes = MaxioEndpointHelpers.Scheme)] async (int subscriptionId, ClaimsPrincipal user, MaxioBilling billing, HttpContext http) =>
            {
                var caller = MaxioEndpointHelpers.Caller(user);
                MaxioEndpointHelpers.Positive(subscriptionId, "subscriptionId");
                return Results.Ok(await billing.Bounded(ct => billing.Get(subscriptionId, caller, ct), http.RequestAborted));
            })
            .Produces<SubscriptionDto>().WithTags("MaxioEndpoints");
    }
}

/// <summary>Pause, resume, cancel, restart, switch and usage: all act on the caller's own subscription.</summary>
public class SubscriptionStateEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        Map(app, "pause", (b, id, who, ct) => b.Pause(id, who, ct));
        Map(app, "resume", (b, id, who, ct) => b.Resume(id, who, ct));
        Map(app, "cancel", (b, id, who, ct) => b.Cancel(id, who, ct));
        Map(app, "restart", (b, id, who, ct) => b.Restart(id, who, ct));

        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = MaxioEndpointHelpers.Scheme)] async (int subscriptionId, SubscribeRequest request, ClaimsPrincipal user, MaxioBilling billing, HttpContext http) =>
            {
                var caller = MaxioEndpointHelpers.Caller(user);
                MaxioEndpointHelpers.Positive(subscriptionId, "subscriptionId");
                return Results.Ok(await billing.Bounded(ct => billing.Switch(subscriptionId, caller, request?.PlanHandle, ct), http.RequestAborted));
            })
            .Produces<SubscriptionDto>().WithTags("MaxioEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId}/usage",
            [Authorize(AuthenticationSchemes = MaxioEndpointHelpers.Scheme)] async (int subscriptionId, string? date, ClaimsPrincipal user, MaxioBilling billing, HttpContext http) =>
            {
                var caller = MaxioEndpointHelpers.Caller(user);
                MaxioEndpointHelpers.Positive(subscriptionId, "subscriptionId");
                var day = MaxioEndpointHelpers.ParseDate(date, "date");
                return Results.Ok(await billing.Bounded(ct => billing.Usage(subscriptionId, caller, day, ct), http.RequestAborted));
            })
            .Produces<UsageDto>().WithTags("MaxioEndpoints");
    }

    private static void Map(IEndpointRouteBuilder app, string action, Func<MaxioBilling, int, string, CancellationToken, Task<SubscriptionDto>> op)
    {
        app.MapPost($"api/subscriptions/{{subscriptionId}}/{action}",
            [Authorize(AuthenticationSchemes = MaxioEndpointHelpers.Scheme)] async (int subscriptionId, ClaimsPrincipal user, MaxioBilling billing, HttpContext http) =>
            {
                var caller = MaxioEndpointHelpers.Caller(user);
                MaxioEndpointHelpers.Positive(subscriptionId, "subscriptionId");
                return Results.Ok(await billing.Bounded(ct => op(billing, subscriptionId, caller, ct), http.RequestAborted));
            })
            .Produces<SubscriptionDto>().WithTags("MaxioEndpoints");
    }
}

/// <summary>Staff (administrators) endpoints.</summary>
public class MaxioAdminEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = MaxioEndpointHelpers.Admins, AuthenticationSchemes = MaxioEndpointHelpers.Scheme)] async (CreatePlanRequest request, MaxioBilling billing, HttpContext http) =>
            {
                var plan = await billing.Bounded(ct => billing.CreatePlan(request?.Name, request?.MonthlyPrice ?? 0, request?.BrandId ?? 0, ct), http.RequestAborted);
                return Results.Created($"api/plans/{plan.Id}", plan);
            })
            .Produces<PlanDto>(201).WithTags("MaxioEndpoints");

        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = MaxioEndpointHelpers.Admins, AuthenticationSchemes = MaxioEndpointHelpers.Scheme)] async (int planId, CurrencyPriceRequest request, MaxioBilling billing, HttpContext http) =>
            {
                var result = await billing.Bounded(ct => billing.SetCurrencyPrice(planId, request?.Currency, request?.Price ?? 0, ct), http.RequestAborted);
                return Results.Ok(result);
            })
            .Produces<CurrencyPriceDto>().WithTags("MaxioEndpoints");

        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
            [Authorize(Roles = MaxioEndpointHelpers.Admins, AuthenticationSchemes = MaxioEndpointHelpers.Scheme)] async (int subscriptionId, NextBillingDateRequest request, MaxioBilling billing, HttpContext http) =>
            {
                MaxioEndpointHelpers.Positive(subscriptionId, "subscriptionId");
                var date = MaxioEndpointHelpers.ParseDate(request?.NextBillingDate, "nextBillingDate");
                return Results.Ok(await billing.Bounded(ct => billing.SetNextBillingDate(subscriptionId, date, ct), http.RequestAborted));
            })
            .Produces<SubscriptionDto>().WithTags("MaxioEndpoints");
    }
}

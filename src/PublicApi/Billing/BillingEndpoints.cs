using System;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal static class BillingHttp
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    /// <summary>The shopper's identity comes from the JWT, never from the request.</summary>
    public static string? Shopper(ClaimsPrincipal user)
    {
        var name = new[] { ClaimTypes.Name, "unique_name", "name" }
            .Select(t => user.FindFirst(t)?.Value)
            .FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
        return name?.Trim().ToLowerInvariant();
    }

    public static string? Email(ClaimsPrincipal user) =>
        user.FindFirst(ClaimTypes.Email)?.Value ?? user.FindFirst("email")?.Value;

    public static IResult Fail(int status, string message) =>
        Results.Json(new ErrorDetails { StatusCode = status, Message = message }, statusCode: status);

    /// <summary>Runs a handler; the app's own refusals leave as a 4xx with a reason.</summary>
    public static async Task<IResult> Run(ClaimsPrincipal user, bool needShopper, Func<string, Task<IResult>> handler)
    {
        var shopper = Shopper(user);
        if (needShopper && shopper == null) return Fail(401, "The token carries no identity.");
        try
        {
            return await handler(shopper ?? string.Empty);
        }
        catch (BillingException ex)
        {
            return Fail(ex.StatusCode, ex.Message);
        }
    }

    public static IResult Id(string raw, out int id)
    {
        if (int.TryParse(raw, out id) && id > 0) return null!;
        return Fail(400, "The id must be a positive integer.");
    }
}

/// <summary>Lists the plans a shopper can subscribe to.</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = BillingHttp.Scheme)] (ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                BillingHttp.Run(user, false, async _ => Results.Ok(await billing.ListPlans(ct))))
            .Produces<PlanListResponse>().WithTags("BillingEndpoints");
    }
}

/// <summary>Subscribes the signed-in shopper to a plan without card details.</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = BillingHttp.Scheme)] (SubscribeRequest request, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                BillingHttp.Run(user, true, async shopper =>
                {
                    var sub = await billing.Subscribe(shopper, request.Handle, BillingHttp.Email(user), ct);
                    return Results.Created($"api/subscriptions/{sub.SubscriptionId}", sub);
                }))
            .Produces<SubscriptionDto>(201).WithTags("BillingEndpoints");
    }
}

/// <summary>Shows one of the shopper's subscriptions, with whether it is paid.</summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}",
            [Authorize(AuthenticationSchemes = BillingHttp.Scheme)] (string subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                BillingHttp.Run(user, true, async shopper =>
                    BillingHttp.Id(subscriptionId, out var id) ?? Results.Ok(await billing.Get(shopper, id, ct))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

/// <summary>Pause, resume, cancel, restart and switch: one POST per transition.</summary>
public class SubscriptionActionEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        Map(app, "pause", (b, s, id, _, ct) => b.Pause(s, id, ct));
        Map(app, "resume", (b, s, id, _, ct) => b.Resume(s, id, ct));
        Map(app, "cancel", (b, s, id, _, ct) => b.Cancel(s, id, ct));
        Map(app, "restart", (b, s, id, _, ct) => b.Restart(s, id, ct));
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = BillingHttp.Scheme)] (string subscriptionId, SubscribeRequest request, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                BillingHttp.Run(user, true, async shopper =>
                    BillingHttp.Id(subscriptionId, out var id) ?? Results.Ok(await billing.Switch(shopper, id, request.Handle, ct))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }

    private static void Map(IEndpointRouteBuilder app, string action,
        Func<BillingService, string, int, object?, CancellationToken, Task<SubscriptionDto>> op)
    {
        app.MapPost($"api/subscriptions/{{subscriptionId}}/{action}",
            [Authorize(AuthenticationSchemes = BillingHttp.Scheme)] (string subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                BillingHttp.Run(user, true, async shopper =>
                    BillingHttp.Id(subscriptionId, out var id) ?? Results.Ok(await op(billing, shopper, id, null, ct))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

/// <summary>Shows the shopper's metered usage on one day.</summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}/usage",
            [Authorize(AuthenticationSchemes = BillingHttp.Scheme)] (string subscriptionId, string? date, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                BillingHttp.Run(user, true, async shopper =>
                {
                    if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var day))
                        return BillingHttp.Fail(400, "The date query parameter must be a real calendar date in YYYY-MM-DD format.");
                    return BillingHttp.Id(subscriptionId, out var id) ?? Results.Ok(await billing.Usage(shopper, id, day, ct));
                }))
            .Produces<UsageResponse>().WithTags("BillingEndpoints");
    }
}

/// <summary>Staff add a plan with its name, monthly price and catalog brand.</summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BillingHttp.Admins, AuthenticationSchemes = BillingHttp.Scheme)] (CreatePlanRequest request, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                BillingHttp.Run(user, false, async _ =>
                {
                    var plan = await billing.CreatePlan(request, ct);
                    return Results.Created($"api/plans/{plan.Handle}", plan);
                }))
            .Produces<CreatedPlanDto>(201).WithTags("BillingEndpoints");
    }
}

/// <summary>Staff price a plan in another currency.</summary>
public class CreateCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = BillingHttp.Admins, AuthenticationSchemes = BillingHttp.Scheme)] (string planId, CurrencyPriceRequest request, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                BillingHttp.Run(user, false, async _ =>
                    BillingHttp.Id(planId, out var id) ?? Results.Ok(await billing.AddCurrencyPrice(id, request, ct))))
            .Produces<CurrencyPriceDto>().WithTags("BillingEndpoints");
    }
}

/// <summary>Staff set the date a subscriber is next billed.</summary>
public class SetNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
            [Authorize(Roles = BillingHttp.Admins, AuthenticationSchemes = BillingHttp.Scheme)] (string subscriptionId, NextBillingDateRequest request, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                BillingHttp.Run(user, false, async _ =>
                    BillingHttp.Id(subscriptionId, out var id) ?? Results.Ok(await billing.SetNextBillingDate(id, request.Value, ct))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

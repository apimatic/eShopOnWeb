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

public class SubscribeRequest { public string? PlanHandle { get; set; } }
public class SwitchRequest { public string? PlanHandle { get; set; } }
public class CreatePlanRequest
{
    public string? Name { get; set; }
    public decimal? Price { get; set; }
    public int? BrandId { get; set; }
    public string? Brand { get; set; }
}
public class CurrencyPriceRequest { public string? Currency { get; set; } public decimal? Price { get; set; } }
public class NextBillingDateRequest { public string? Date { get; set; } }

internal static class MaxioHttp
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    public static string? Shopper(ClaimsPrincipal user)
    {
        var name = user.Identity?.Name ?? user.FindFirst(ClaimTypes.Name)?.Value;
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    public static IResult Error(int status, string message) =>
        Results.Json(new { statusCode = status, message }, statusCode: status);

    public static async Task<IResult> Run(ClaimsPrincipal user, Func<string, Task<IResult>> action)
    {
        var shopper = Shopper(user);
        if (shopper == null) return Error(401, "The token carries no user name.");
        return await Run(() => action(shopper));
    }

    public static async Task<IResult> Run(Func<Task<IResult>> action)
    {
        try { return await action(); }
        catch (MaxioFailure f) { return Error(f.Status, f.Message); }
    }
}

public class PlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = MaxioHttp.Scheme)] (MaxioBilling billing, CancellationToken ct) =>
                MaxioHttp.Run(async () =>
                {
                    var (plans, truncated) = await billing.OfferedPlans(ct);
                    return Results.Ok(new { plans, truncated });
                }))
            .WithTags("MaxioEndpoints");
}

public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = MaxioHttp.Scheme)] (SubscribeRequest? request, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                MaxioHttp.Run(user, async shopper =>
                {
                    var dto = await billing.Subscribe(shopper, request?.PlanHandle, ct);
                    return Results.Created($"api/subscriptions/{dto.Id}", dto);
                }))
            .WithTags("MaxioEndpoints");
}

public class SubscriptionGetEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = MaxioHttp.Scheme)] (int subscriptionId, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                MaxioHttp.Run(user, async shopper => Results.Ok(await billing.Get(shopper, subscriptionId, ct))))
            .WithTags("MaxioEndpoints");
}

public class SubscriptionActionEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        Map(app, "pause", (b, s, id, ct) => b.Pause(s, id, ct));
        Map(app, "resume", (b, s, id, ct) => b.Resume(s, id, ct));
        Map(app, "cancel", (b, s, id, ct) => b.Cancel(s, id, ct));
        Map(app, "restart", (b, s, id, ct) => b.Restart(s, id, ct));

        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = MaxioHttp.Scheme)] (int subscriptionId, SwitchRequest? request, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                MaxioHttp.Run(user, async shopper => Results.Ok(await billing.Switch(shopper, subscriptionId, request?.PlanHandle, ct))))
            .WithTags("MaxioEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = MaxioHttp.Scheme)] (int subscriptionId, string? date, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                MaxioHttp.Run(user, async shopper =>
                {
                    if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                        return MaxioHttp.Error(400, "date is required in the format YYYY-MM-DD.");
                    return Results.Ok(await billing.Usage(shopper, subscriptionId, day, ct));
                }))
            .WithTags("MaxioEndpoints");
    }

    private static void Map(IEndpointRouteBuilder app, string action, Func<MaxioBilling, string, int, CancellationToken, Task<SubscriptionDto>> op) =>
        app.MapPost($"api/subscriptions/{{subscriptionId:int}}/{action}",
            [Authorize(AuthenticationSchemes = MaxioHttp.Scheme)] (int subscriptionId, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                MaxioHttp.Run(user, async shopper => Results.Ok(await op(billing, shopper, subscriptionId, ct))))
            .WithTags("MaxioEndpoints");
}

public class AdminPlanEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = MaxioHttp.Admins, AuthenticationSchemes = MaxioHttp.Scheme)] (CreatePlanRequest? request, MaxioBilling billing, CancellationToken ct) =>
                MaxioHttp.Run(async () =>
                {
                    if (request == null) return MaxioHttp.Error(400, "A request body is required.");
                    var plan = await billing.CreatePlan(request.Name, request.Price, request.BrandId, request.Brand, ct);
                    return Results.Created("api/plans", plan);
                }))
            .WithTags("MaxioEndpoints");

        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = MaxioHttp.Admins, AuthenticationSchemes = MaxioHttp.Scheme)] (int planId, CurrencyPriceRequest? request, MaxioBilling billing, CancellationToken ct) =>
                MaxioHttp.Run(async () =>
                {
                    if (request == null) return MaxioHttp.Error(400, "A request body is required.");
                    return Results.Ok(await billing.AddCurrencyPrice(planId, request.Currency, request.Price, ct));
                }))
            .WithTags("MaxioEndpoints");

        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = MaxioHttp.Admins, AuthenticationSchemes = MaxioHttp.Scheme)] (int subscriptionId, NextBillingDateRequest? request, MaxioBilling billing, CancellationToken ct) =>
                MaxioHttp.Run(async () =>
                {
                    if (!DateOnly.TryParseExact(request?.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                        return MaxioHttp.Error(400, "date is required in the format YYYY-MM-DD.");
                    return Results.Ok(await billing.SetNextBillingDate(subscriptionId, date, ct));
                }))
            .WithTags("MaxioEndpoints");
    }
}

using System;
using System.Linq;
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

public record SubscribeRequest(string? PlanHandle);
public record SwitchPlanRequest(string? PlanHandle);
public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, string? Brand, int? BrandId);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? Date);

internal static class BillingHttp
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    /// <summary>Turns a refused request into its 4xx/5xx status with a reason.</summary>
    public static async Task<IResult> Handle(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (BillingException ex)
        {
            return Results.Json(new { error = ex.Message }, statusCode: ex.StatusCode);
        }
    }
}

public class PlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = BillingHttp.Scheme)] (BillingService billing, CancellationToken ct) =>
                BillingHttp.Handle(async () => Results.Ok(new { plans = await billing.ListPlans(ct) })))
            .WithTags("BillingEndpoints");
    }
}

public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = BillingHttp.Scheme)] (SubscribeRequest? request, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                BillingHttp.Handle(async () =>
                {
                    var sub = await billing.Subscribe(user, request?.PlanHandle, ct);
                    return Results.Created($"api/subscriptions/{sub.Id}", sub);
                }))
            .WithTags("BillingEndpoints");
    }
}

public class SubscriptionGetEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}",
            [Authorize(AuthenticationSchemes = BillingHttp.Scheme)] (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                BillingHttp.Handle(async () => Results.Ok(await billing.Get(user, subscriptionId, ct))))
            .WithTags("BillingEndpoints");
    }
}

public class SubscriptionLifecycleEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/pause",
            [Authorize(AuthenticationSchemes = BillingHttp.Scheme)] (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                BillingHttp.Handle(async () => Results.Ok(await billing.Pause(user, subscriptionId, ct))))
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId}/resume",
            [Authorize(AuthenticationSchemes = BillingHttp.Scheme)] (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                BillingHttp.Handle(async () => Results.Ok(await billing.Resume(user, subscriptionId, ct))))
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = BillingHttp.Scheme)] (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                BillingHttp.Handle(async () => Results.Ok(await billing.Cancel(user, subscriptionId, ct))))
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId}/restart",
            [Authorize(AuthenticationSchemes = BillingHttp.Scheme)] (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                BillingHttp.Handle(async () => Results.Ok(await billing.Restart(user, subscriptionId, ct))))
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = BillingHttp.Scheme)] (int subscriptionId, SwitchPlanRequest? request, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                BillingHttp.Handle(async () => Results.Ok(await billing.Switch(user, subscriptionId, request?.PlanHandle, ct))))
            .WithTags("BillingEndpoints");
    }
}

public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}/usage",
            [Authorize(AuthenticationSchemes = BillingHttp.Scheme)] (int subscriptionId, string? date, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                BillingHttp.Handle(async () =>
                {
                    var (day, usages, truncated) = await billing.Usage(user, subscriptionId, date, ct);
                    return Results.Ok(new { date = day.ToString("yyyy-MM-dd"), usages, truncated });
                }))
            .WithTags("BillingEndpoints");
    }
}

public class AdminPlanEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BillingHttp.Admin, AuthenticationSchemes = BillingHttp.Scheme)] (CreatePlanRequest? request, BillingService billing, CancellationToken ct) =>
                BillingHttp.Handle(async () =>
                {
                    var plan = await billing.CreatePlan(request?.Name, request?.MonthlyPrice, request?.Brand, request?.BrandId, ct);
                    return Results.Created($"api/plans", plan);
                }))
            .WithTags("BillingEndpoints");

        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = BillingHttp.Admin, AuthenticationSchemes = BillingHttp.Scheme)] (int planId, CurrencyPriceRequest? request, BillingService billing, CancellationToken ct) =>
                BillingHttp.Handle(async () =>
                    Results.Ok(new { currencyPrices = await billing.AddCurrencyPrice(planId, request?.Currency, request?.Price, ct) })))
            .WithTags("BillingEndpoints");

        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
            [Authorize(Roles = BillingHttp.Admin, AuthenticationSchemes = BillingHttp.Scheme)] (int subscriptionId, NextBillingDateRequest? request, BillingService billing, CancellationToken ct) =>
                BillingHttp.Handle(async () => Results.Ok(await billing.SetNextBillingDate(subscriptionId, request?.Date, ct))))
            .WithTags("BillingEndpoints");
    }
}

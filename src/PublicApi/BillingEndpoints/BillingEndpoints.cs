using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>Shared plumbing for the billing endpoints: JWT identity and BillingException to 4xx/5xx.</summary>
internal static class BillingHttp
{
    public const string SCHEME = JwtBearerDefaults.AuthenticationScheme;

    public static string? UserName(ClaimsPrincipal user) => user.FindFirstValue(ClaimTypes.Name);

    public static IResult Error(BillingException ex) =>
        Results.Json(new { statusCode = ex.StatusCode, message = ex.Message }, statusCode: ex.StatusCode);

    public static async Task<IResult> Run(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (BillingException ex)
        {
            return Error(ex);
        }
    }

    public static Task<IResult> RunAsShopper<T>(ClaimsPrincipal principal, Func<string, Task<T>> action) => Run(async () =>
    {
        var name = UserName(principal);
        if (string.IsNullOrEmpty(name)) return Results.Unauthorized();
        return Results.Ok(await action(name));
    });
}

/// <summary>Plans a shopper can subscribe to.</summary>
public class PlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = BillingHttp.SCHEME)] (MaxioBillingService b, CancellationToken ct) =>
                BillingHttp.Run(async () => Results.Ok(await b.ListPlansAsync(ct))))
            .Produces<PlansResponse>().WithTags("BillingEndpoints");
    }
}

/// <summary>Subscribe the signed-in shopper to a plan (no card details).</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = BillingHttp.SCHEME)] (SubscribeRequest request, MaxioBillingService b, ClaimsPrincipal u, CancellationToken ct) =>
                BillingHttp.RunAsShopper(u, n => b.SubscribeAsync(n, request.PlanHandle, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

/// <summary>Read, pause, resume, cancel, restart, switch and usage of a shopper's own subscription.</summary>
public class SubscriptionEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        const string scheme = BillingHttp.SCHEME;

        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = scheme)] (int subscriptionId, MaxioBillingService b, ClaimsPrincipal u, CancellationToken ct) =>
                BillingHttp.RunAsShopper(u, n => b.GetAsync(subscriptionId, n, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = scheme)] (int subscriptionId, MaxioBillingService b, ClaimsPrincipal u, CancellationToken ct) =>
                BillingHttp.RunAsShopper(u, n => b.PauseAsync(subscriptionId, n, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = scheme)] (int subscriptionId, MaxioBillingService b, ClaimsPrincipal u, CancellationToken ct) =>
                BillingHttp.RunAsShopper(u, n => b.ResumeAsync(subscriptionId, n, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = scheme)] (int subscriptionId, MaxioBillingService b, ClaimsPrincipal u, CancellationToken ct) =>
                BillingHttp.RunAsShopper(u, n => b.CancelAsync(subscriptionId, n, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = scheme)] (int subscriptionId, MaxioBillingService b, ClaimsPrincipal u, CancellationToken ct) =>
                BillingHttp.RunAsShopper(u, n => b.RestartAsync(subscriptionId, n, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = scheme)] (int subscriptionId, SwitchRequest request, MaxioBillingService b, ClaimsPrincipal u, CancellationToken ct) =>
                BillingHttp.RunAsShopper(u, n => b.SwitchAsync(subscriptionId, n, request.PlanHandle, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = scheme)] (int subscriptionId, string? date, MaxioBillingService b, ClaimsPrincipal u, CancellationToken ct) =>
                BillingHttp.RunAsShopper(u, n => b.UsageAsync(subscriptionId, n, date, ct)))
            .Produces<UsageResponse>().WithTags("BillingEndpoints");
    }
}

/// <summary>Staff-only plan and billing-date management.</summary>
public class AdminBillingEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        const string roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

        app.MapPost("api/admin/plans",
            [Authorize(Roles = roles, AuthenticationSchemes = BillingHttp.SCHEME)] (CreatePlanRequest request, MaxioBillingService b, CancellationToken ct) =>
                BillingHttp.Run(async () =>
                {
                    var plan = await b.CreatePlanAsync(request, ct);
                    return Results.Created($"api/admin/plans/{plan.Id}", plan);
                }))
            .Produces<PlanDto>(StatusCodes.Status201Created).WithTags("BillingEndpoints");

        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = roles, AuthenticationSchemes = BillingHttp.SCHEME)] (int planId, CurrencyPriceRequest request, MaxioBillingService b, CancellationToken ct) =>
                BillingHttp.Run(async () => Results.Ok(await b.AddCurrencyPriceAsync(planId, request, ct))))
            .Produces<CurrencyPriceDto>().WithTags("BillingEndpoints");

        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = roles, AuthenticationSchemes = BillingHttp.SCHEME)] (int subscriptionId, NextBillingDateRequest request, MaxioBillingService b, CancellationToken ct) =>
                BillingHttp.Run(async () => Results.Ok(await b.SetNextBillingDateAsync(subscriptionId, request.Date, ct))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

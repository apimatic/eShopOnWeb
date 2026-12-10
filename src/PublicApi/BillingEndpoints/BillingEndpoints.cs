using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

internal static class BillingEndpointHelpers
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    /// <summary>The caller's identity: the JWT name claim (the only identity claim the API issues).</summary>
    public static string? Shopper(HttpContext http) => http.User.FindFirst(ClaimTypes.Name)?.Value;

    public static async Task<IResult> Run<T>(BillingService billing, HttpContext http, Func<CancellationToken, Task<T>> work, Func<T, IResult>? ok = null)
    {
        try
        {
            var result = await billing.RunAsync(work, http.RequestAborted);
            return ok != null ? ok(result) : Results.Ok(result);
        }
        catch (BillingException ex)
        {
            return Results.Problem(detail: ex.Message, statusCode: ex.StatusCode, title: Title(ex.StatusCode),
                extensions: new Dictionary<string, object?> { ["traceId"] = http.TraceIdentifier });
        }
    }

    public static IResult NoShopper() => Results.Problem(detail: "The token carries no user name.", statusCode: 401, title: "Unauthorized");

    private static string Title(int code) => code switch
    {
        400 => "Bad request", 404 => "Not found", 409 => "Conflict", 422 => "Unprocessable", 502 => "Billing provider error",
        503 => "Billing provider busy", 504 => "Billing provider timeout", _ => "Error",
    };
}

public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = BillingEndpointHelpers.Scheme)]
            (BillingService billing, HttpContext http) =>
                BillingEndpointHelpers.Run(billing, http, ct => billing.ListPlansAsync(ct)))
            .Produces<ListPlansResponse>().WithTags("BillingEndpoints");
}

public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = BillingEndpointHelpers.Scheme)]
            (SubscribeRequest request, BillingService billing, HttpContext http) =>
            {
                var shopper = BillingEndpointHelpers.Shopper(http);
                if (shopper == null) return Task.FromResult(BillingEndpointHelpers.NoShopper());
                return BillingEndpointHelpers.Run(billing, http, ct => billing.SubscribeAsync(shopper, request.PlanHandle, ct),
                    dto => Results.Created($"api/subscriptions/{dto.SubscriptionId}", dto));
            })
            .Produces<SubscriptionDto>(201).WithTags("BillingEndpoints");
}

public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = BillingEndpointHelpers.Scheme)]
            (int subscriptionId, BillingService billing, HttpContext http) =>
            {
                var shopper = BillingEndpointHelpers.Shopper(http);
                if (shopper == null) return Task.FromResult(BillingEndpointHelpers.NoShopper());
                return BillingEndpointHelpers.Run(billing, http, ct => billing.GetAsync(shopper, subscriptionId, ct));
            })
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

public class SubscriptionActionEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        Map(app, "pause", (b, s, id, ct) => b.PauseAsync(s, id, ct));
        Map(app, "resume", (b, s, id, ct) => b.ResumeAsync(s, id, ct));
        Map(app, "cancel", (b, s, id, ct) => b.CancelAsync(s, id, ct));
        Map(app, "restart", (b, s, id, ct) => b.RestartAsync(s, id, ct));

        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = BillingEndpointHelpers.Scheme)]
            (int subscriptionId, SwitchRequest request, BillingService billing, HttpContext http) =>
            {
                var shopper = BillingEndpointHelpers.Shopper(http);
                if (shopper == null) return Task.FromResult(BillingEndpointHelpers.NoShopper());
                return BillingEndpointHelpers.Run(billing, http, ct => billing.SwitchAsync(shopper, subscriptionId, request.PlanHandle, ct));
            })
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = BillingEndpointHelpers.Scheme)]
            (int subscriptionId, [FromQuery] string? date, BillingService billing, HttpContext http) =>
            {
                var shopper = BillingEndpointHelpers.Shopper(http);
                if (shopper == null) return Task.FromResult(BillingEndpointHelpers.NoShopper());
                return BillingEndpointHelpers.Run(billing, http, ct => billing.UsageAsync(shopper, subscriptionId, date, ct));
            })
            .Produces<UsageResponse>().WithTags("BillingEndpoints");
    }

    private static void Map(IEndpointRouteBuilder app, string action,
        Func<BillingService, string, int, CancellationToken, Task<SubscriptionDto>> op) =>
        app.MapPost($"api/subscriptions/{{subscriptionId:int}}/{action}",
            [Authorize(AuthenticationSchemes = BillingEndpointHelpers.Scheme)]
            (int subscriptionId, BillingService billing, HttpContext http) =>
            {
                var shopper = BillingEndpointHelpers.Shopper(http);
                if (shopper == null) return Task.FromResult(BillingEndpointHelpers.NoShopper());
                return BillingEndpointHelpers.Run(billing, http, ct => op(billing, shopper, subscriptionId, ct));
            })
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

public class AdminPlanEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BillingEndpointHelpers.Admin, AuthenticationSchemes = BillingEndpointHelpers.Scheme)]
            (CreatePlanRequest request, BillingService billing, HttpContext http) =>
                BillingEndpointHelpers.Run(billing, http, ct => billing.CreatePlanAsync(request, ct),
                    dto => Results.Created("api/plans", dto)))
            .Produces<PlanDto>(201).WithTags("BillingEndpoints");

        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = BillingEndpointHelpers.Admin, AuthenticationSchemes = BillingEndpointHelpers.Scheme)]
            (int planId, CurrencyPriceRequest request, BillingService billing, HttpContext http) =>
                BillingEndpointHelpers.Run(billing, http, ct => billing.AddCurrencyPriceAsync(planId, request, ct),
                    r => Results.Created($"api/admin/plans/{planId}/currency-prices", r)))
            .WithTags("BillingEndpoints");

        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = BillingEndpointHelpers.Admin, AuthenticationSchemes = BillingEndpointHelpers.Scheme)]
            (int subscriptionId, NextBillingDateRequest request, BillingService billing, HttpContext http) =>
                BillingEndpointHelpers.Run(billing, http, ct => billing.SetNextBillingDateAsync(subscriptionId, request.Date, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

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

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal static class BillingHttp
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    /// <summary>Runs a billing action and answers a 4xx/5xx with a reason when the app cannot carry it out.</summary>
    public static async Task<IResult> Respond<T>(Func<Task<T>> action)
    {
        try
        {
            return Results.Ok(await action());
        }
        catch (BillingException ex)
        {
            return Results.Json(new { statusCode = ex.StatusCode, message = ex.Message }, statusCode: ex.StatusCode);
        }
    }

    public static string UserName(ClaimsPrincipal principal) => principal.Identity?.Name ?? string.Empty;
}

/// <summary>List the plans a shopper can subscribe to</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = BillingHttp.Scheme)] (BillingService billing, CancellationToken ct) =>
                BillingHttp.Respond(() => billing.ListPlans(ct)))
            .Produces<ListPlansResponse>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Subscribe the signed-in shopper to a plan</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = BillingHttp.Scheme)] (SubscribeRequest request, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                BillingHttp.Respond(() => billing.Subscribe(BillingHttp.UserName(user), request.PlanHandle, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Show one of the shopper's subscriptions</summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = BillingHttp.Scheme)] (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                BillingHttp.Respond(() => billing.Get(BillingHttp.UserName(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Pause, resume, cancel, restart and switch the plan of a subscription</summary>
public class SubscriptionActionEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = BillingHttp.Scheme)] (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                BillingHttp.Respond(() => billing.Pause(BillingHttp.UserName(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = BillingHttp.Scheme)] (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                BillingHttp.Respond(() => billing.Resume(BillingHttp.UserName(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = BillingHttp.Scheme)] (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                BillingHttp.Respond(() => billing.Cancel(BillingHttp.UserName(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = BillingHttp.Scheme)] (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                BillingHttp.Respond(() => billing.Restart(BillingHttp.UserName(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = BillingHttp.Scheme)] (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                BillingHttp.Respond(() => billing.Switch(BillingHttp.UserName(user), subscriptionId, request.PlanHandle, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

/// <summary>Metered usage of a subscription on one day</summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = BillingHttp.Scheme)] (int subscriptionId, string? date, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                BillingHttp.Respond(async () =>
                {
                    if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                        throw new BillingException(400, "date is required and must be a calendar date in the form YYYY-MM-DD.");
                    return await billing.UsageForDay(BillingHttp.UserName(user), subscriptionId, day, ct);
                }))
            .Produces<DailyUsageResponse>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Staff: add a plan</summary>
public class AdminCreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BillingHttp.Admins, AuthenticationSchemes = BillingHttp.Scheme)] (CreatePlanRequest request, BillingService billing, CancellationToken ct) =>
                BillingHttp.Respond(() => billing.CreatePlan(request, ct)))
            .Produces<PlanDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Staff: price a plan in another currency</summary>
public class AdminCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = BillingHttp.Admins, AuthenticationSchemes = BillingHttp.Scheme)] (int planId, CurrencyPriceRequest request, BillingService billing, CancellationToken ct) =>
                BillingHttp.Respond(() => billing.SetCurrencyPrice(planId, request, ct)))
            .Produces<CurrencyPriceDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Staff: set the date a subscriber is next billed</summary>
public class AdminNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = BillingHttp.Admins, AuthenticationSchemes = BillingHttp.Scheme)] (int subscriptionId, NextBillingDateRequest request, BillingService billing, CancellationToken ct) =>
                BillingHttp.Respond(() => billing.SetNextBillingDate(subscriptionId, request.Date, ct)))
            .Produces<NextBillingDateDto>()
            .WithTags("BillingEndpoints");
    }
}

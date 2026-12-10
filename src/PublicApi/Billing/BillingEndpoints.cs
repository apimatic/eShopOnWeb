using System;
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

    public static string? Caller(ClaimsPrincipal user) => user.FindFirstValue(ClaimTypes.Name);

    /// <summary>Runs a billing action; anything the app can't carry out becomes a 4xx (or 502 for the provider) with a reason.</summary>
    public static async Task<IResult> Run<T>(Func<Task<T>> action, bool created = false)
    {
        try
        {
            var result = await action();
            return created ? Results.Json(result, statusCode: StatusCodes.Status201Created) : Results.Ok(result);
        }
        catch (BillingException ex)
        {
            return Results.Json(new ErrorDetails { StatusCode = ex.Status, Message = ex.Message }, statusCode: ex.Status);
        }
    }
}

/// <summary>Lists the plans a shopper can subscribe to.</summary>
public class PlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = BillingHttp.Scheme)] (BillingService billing, CancellationToken ct) =>
                BillingHttp.Run(() => billing.ListPlans(ct)))
            .Produces<PlanListResponse>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>A shopper's subscriptions: subscribe, view, pause/resume, cancel/restart, switch, usage.</summary>
public class SubscriptionEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = BillingHttp.Scheme)] (SubscribeRequest request, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                BillingHttp.Run(() => billing.Subscribe(BillingHttp.Caller(user), request.PlanHandle, ct), created: true))
            .Produces<SubscriptionDto>(StatusCodes.Status201Created).WithTags("BillingEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = BillingHttp.Scheme)] (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                BillingHttp.Run(() => billing.GetSubscription(BillingHttp.Caller(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = BillingHttp.Scheme)] (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                BillingHttp.Run(() => billing.Pause(BillingHttp.Caller(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = BillingHttp.Scheme)] (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                BillingHttp.Run(() => billing.Resume(BillingHttp.Caller(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = BillingHttp.Scheme)] (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                BillingHttp.Run(() => billing.Cancel(BillingHttp.Caller(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = BillingHttp.Scheme)] (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                BillingHttp.Run(() => billing.Restart(BillingHttp.Caller(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = BillingHttp.Scheme)] (int subscriptionId, SwitchRequest request, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                BillingHttp.Run(() => billing.Switch(BillingHttp.Caller(user), subscriptionId, request.PlanHandle, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = BillingHttp.Scheme)] (int subscriptionId, string? date, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                BillingHttp.Run(() => billing.UsageForDay(BillingHttp.Caller(user), subscriptionId, date, ct)))
            .Produces<UsageResponse>().WithTags("BillingEndpoints");
    }
}

/// <summary>Staff: add plans, price them in other currencies, set the next billing date.</summary>
public class BillingAdminEndpoints : IEndpoint
{
    private const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = Admins, AuthenticationSchemes = BillingHttp.Scheme)] (CreatePlanRequest request, BillingService billing, CancellationToken ct) =>
                BillingHttp.Run(() => billing.CreatePlan(request, ct), created: true))
            .Produces<PlanDto>(StatusCodes.Status201Created).WithTags("BillingEndpoints");

        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = Admins, AuthenticationSchemes = BillingHttp.Scheme)] (int planId, CurrencyPriceRequest request, BillingService billing, CancellationToken ct) =>
                BillingHttp.Run(() => billing.AddCurrencyPrice(planId, request, ct)))
            .Produces<CurrencyPriceDto>().WithTags("BillingEndpoints");

        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = Admins, AuthenticationSchemes = BillingHttp.Scheme)] (int subscriptionId, NextBillingDateRequest request, BillingService billing, CancellationToken ct) =>
                BillingHttp.Run(() => billing.SetNextBillingDate(subscriptionId, request.Date, ct)))
            .Produces<NextBillingDateDto>().WithTags("BillingEndpoints");
    }
}

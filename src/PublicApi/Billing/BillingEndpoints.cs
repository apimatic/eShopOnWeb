using System;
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

internal static class BillingEndpointSupport
{
    public const string ADMIN = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    public const string SCHEME = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>Runs the billing call and turns a refusal into a 4xx/5xx answer with a reason.</summary>
    public static async Task<IResult> Execute<T>(Func<Task<T>> call, int successStatus = StatusCodes.Status200OK)
    {
        try
        {
            var result = await call();
            return successStatus == StatusCodes.Status200OK
                ? Results.Ok(result)
                : Results.Json(result, statusCode: successStatus);
        }
        catch (BillingException ex)
        {
            return Results.Json(new { statusCode = ex.StatusCode, message = ex.Message }, statusCode: ex.StatusCode);
        }
    }

    public static string? Shopper(ClaimsPrincipal user) => user.FindFirstValue(ClaimTypes.Name);

    public static Task<IResult> ForShopper<T>(ClaimsPrincipal user, Func<string, Task<T>> call,
        int successStatus = StatusCodes.Status200OK)
    {
        var who = Shopper(user);
        return who == null
            ? Task.FromResult(Results.Json(new { statusCode = 401, message = "No identity in the token." }, statusCode: 401))
            : Execute(() => call(who), successStatus);
    }
}

/// <summary>Lists the plans a shopper can subscribe to</summary>
public class PlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = BillingEndpointSupport.SCHEME)] (BillingService billing, CancellationToken ct) =>
                BillingEndpointSupport.Execute(() => billing.ListPlans(ct)))
            .Produces<PlansResponse>().WithTags("BillingEndpoints");
    }
}

/// <summary>Subscribes the signed-in shopper to a plan</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = BillingEndpointSupport.SCHEME)] (SubscribeRequest request, ClaimsPrincipal user,
                BillingService billing, CancellationToken ct) =>
                BillingEndpointSupport.ForShopper(user, who => billing.Subscribe(who, request.PlanHandle, ct),
                    StatusCodes.Status201Created))
            .Produces<SubscriptionDto>(StatusCodes.Status201Created).WithTags("BillingEndpoints");
    }
}

/// <summary>Shows one of the shopper's subscriptions, with <c>paid</c></summary>
public class SubscriptionGetEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = BillingEndpointSupport.SCHEME)] (int subscriptionId, ClaimsPrincipal user,
                BillingService billing, CancellationToken ct) =>
                BillingEndpointSupport.ForShopper(user, who => billing.Get(who, subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

/// <summary>Pause, resume, cancel and restart a subscription</summary>
public class SubscriptionStatusEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        Map(app, "pause", (b, who, id, ct) => b.Pause(who, id, ct));
        Map(app, "resume", (b, who, id, ct) => b.Resume(who, id, ct));
        Map(app, "cancel", (b, who, id, ct) => b.Cancel(who, id, ct));
        Map(app, "restart", (b, who, id, ct) => b.Restart(who, id, ct));
    }

    private static void Map(IEndpointRouteBuilder app, string action,
        Func<BillingService, string, int, CancellationToken, Task<SubscriptionDto>> run)
    {
        app.MapPost($"api/subscriptions/{{subscriptionId:int}}/{action}",
            [Authorize(AuthenticationSchemes = BillingEndpointSupport.SCHEME)] (int subscriptionId, ClaimsPrincipal user,
                BillingService billing, CancellationToken ct) =>
                BillingEndpointSupport.ForShopper(user, who => run(billing, who, subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

/// <summary>Switches a subscription to another plan</summary>
public class SubscriptionSwitchEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = BillingEndpointSupport.SCHEME)] (int subscriptionId, SwitchPlanRequest request,
                ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                BillingEndpointSupport.ForShopper(user, who => billing.Switch(who, subscriptionId, request.PlanHandle, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

/// <summary>Metered usage of a subscription on one day</summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = BillingEndpointSupport.SCHEME)] (int subscriptionId, string? date,
                ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                BillingEndpointSupport.ForShopper(user, who => billing.Usage(who, subscriptionId, date, ct)))
            .Produces<UsageResponse>().WithTags("BillingEndpoints");
    }
}

/// <summary>Staff: adds a plan</summary>
public class AdminCreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BillingEndpointSupport.ADMIN, AuthenticationSchemes = BillingEndpointSupport.SCHEME)]
            (CreatePlanRequest request, BillingService billing, CancellationToken ct) =>
                BillingEndpointSupport.Execute(() => billing.CreatePlan(request, ct), StatusCodes.Status201Created))
            .Produces<PlanCreatedDto>(StatusCodes.Status201Created).WithTags("BillingEndpoints");
    }
}

/// <summary>Staff: prices a plan in another currency</summary>
public class AdminCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = BillingEndpointSupport.ADMIN, AuthenticationSchemes = BillingEndpointSupport.SCHEME)]
            (int planId, CurrencyPriceRequest request, BillingService billing, CancellationToken ct) =>
                BillingEndpointSupport.Execute(() => billing.AddCurrencyPrice(planId, request, ct), StatusCodes.Status201Created))
            .Produces<CurrencyPriceDto>(StatusCodes.Status201Created).WithTags("BillingEndpoints");
    }
}

/// <summary>Staff: sets the date a subscriber is next billed</summary>
public class AdminNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = BillingEndpointSupport.ADMIN, AuthenticationSchemes = BillingEndpointSupport.SCHEME)]
            (int subscriptionId, NextBillingDateRequest request, BillingService billing, CancellationToken ct) =>
                BillingEndpointSupport.Execute(() => billing.SetNextBillingDate(subscriptionId, request.Date, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

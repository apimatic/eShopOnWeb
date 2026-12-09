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

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public static class BillingResults
{
    public const string SHOPPER = "[Authorize]";

    /// <summary>Runs a billing call and answers a refused request with its 4xx/5xx status and reason.</summary>
    public static async Task<IResult> Run<T>(Func<Task<T>> call, int successStatus = 200)
    {
        try
        {
            var result = await call();
            return successStatus == 201 ? Results.Json(result, statusCode: 201) : Results.Ok(result);
        }
        catch (BillingException ex)
        {
            return Results.Json(new { statusCode = ex.StatusCode, message = ex.Message }, statusCode: ex.StatusCode);
        }
    }
}

public record SubscribeRequest(string? PlanHandle);
public record SwitchPlanRequest(string? PlanHandle);
public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, string? Brand);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? NextBillingDate);

/// <summary>Lists the plans a shopper can subscribe to</summary>
public class PlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (MaxioBillingService billing, CancellationToken ct) => await BillingResults.Run(() => billing.ListPlans(ct)))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Subscribes the signed-in shopper to a plan (no card details)</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) => await BillingResults.Run(() => billing.Subscribe(user.Identity?.Name, request.PlanHandle, ct), 201))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Shows one of the shopper's subscriptions, including whether it is paid</summary>
public class SubscriptionGetEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) => await BillingResults.Run(() => billing.GetSubscription(user.Identity?.Name, subscriptionId, ct)))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Pauses a subscription of the shopper</summary>
public class SubscriptionPauseEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) => await BillingResults.Run(() => billing.Pause(user.Identity?.Name, subscriptionId, ct)))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Resumes a subscription of the shopper</summary>
public class SubscriptionResumeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) => await BillingResults.Run(() => billing.Resume(user.Identity?.Name, subscriptionId, ct)))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Cancels a subscription of the shopper</summary>
public class SubscriptionCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) => await BillingResults.Run(() => billing.Cancel(user.Identity?.Name, subscriptionId, ct)))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Restarts a subscription of the shopper</summary>
public class SubscriptionRestartEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) => await BillingResults.Run(() => billing.Restart(user.Identity?.Name, subscriptionId, ct)))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Switches a subscription (even a cancelled one) to another plan</summary>
public class SubscriptionSwitchEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) => await BillingResults.Run(() => billing.Switch(user.Identity?.Name, subscriptionId, request.PlanHandle, ct)))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Shows metered usage for one day</summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, string? date, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) => await BillingResults.Run(() => billing.Usage(user.Identity?.Name, subscriptionId, date, ct)))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Staff add a plan (name, monthly price, catalog brand)</summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreatePlanRequest request, MaxioBillingService billing, CancellationToken ct) => await BillingResults.Run(() => billing.CreatePlan(request.Name, request.MonthlyPrice, request.Brand, ct), 201))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Staff price a plan in another currency</summary>
public class PlanCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int planId, CurrencyPriceRequest request, MaxioBillingService billing, CancellationToken ct) => await BillingResults.Run(() => billing.SetCurrencyPrice(planId, request.Currency, request.Price, ct)))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Staff set the date a subscriber is next billed</summary>
public class NextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, NextBillingDateRequest request, MaxioBillingService billing, CancellationToken ct) => await BillingResults.Run(() => billing.SetNextBillingDate(subscriptionId, request.NextBillingDate, ct)))
            .WithTags("BillingEndpoints");
    }
}

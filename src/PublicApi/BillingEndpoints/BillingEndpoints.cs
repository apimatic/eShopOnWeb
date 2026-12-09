using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

internal static class Caller
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    /// <summary>The signed-in shopper's user name, from the JWT.</summary>
    public static string UserName(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.Name) ?? user.Identity?.Name
        ?? throw new BillingException(401, "The token carries no user name.");
}

/// <summary>List the plans a shopper can subscribe to</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = Caller.Scheme)] async (PlanService plans) =>
                Results.Ok(await plans.ListOfferedAsync()))
           .Produces<ListPlansResponse>().WithTags("BillingEndpoints");
    }
}

/// <summary>Subscribe to a plan, without card details</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = Caller.Scheme)] async (SubscribeRequest request, ClaimsPrincipal user, SubscriptionService subs) =>
            {
                var created = await subs.SubscribeAsync(Caller.UserName(user), request);
                return Results.Created($"api/subscriptions/{created.Id}", created);
            })
           .Produces<SubscriptionDto>(201).WithTags("BillingEndpoints");
    }
}

/// <summary>One of the caller's subscriptions</summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = Caller.Scheme)] async (int subscriptionId, ClaimsPrincipal user, SubscriptionService subs) =>
                Results.Ok(await subs.GetAsync(Caller.UserName(user), subscriptionId)))
           .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

/// <summary>Pause, resume, cancel and restart a subscription</summary>
public class SubscriptionStateEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = Caller.Scheme)] async (int subscriptionId, ClaimsPrincipal user, SubscriptionService subs) =>
                Results.Ok(await subs.PauseAsync(Caller.UserName(user), subscriptionId)))
           .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = Caller.Scheme)] async (int subscriptionId, ClaimsPrincipal user, SubscriptionService subs) =>
                Results.Ok(await subs.ResumeAsync(Caller.UserName(user), subscriptionId)))
           .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = Caller.Scheme)] async (int subscriptionId, ClaimsPrincipal user, SubscriptionService subs) =>
                Results.Ok(await subs.CancelAsync(Caller.UserName(user), subscriptionId)))
           .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = Caller.Scheme)] async (int subscriptionId, ClaimsPrincipal user, SubscriptionService subs) =>
                Results.Ok(await subs.RestartAsync(Caller.UserName(user), subscriptionId)))
           .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

/// <summary>Switch a subscription to another plan</summary>
public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = Caller.Scheme)] async (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, SubscriptionService subs) =>
                Results.Ok(await subs.SwitchAsync(Caller.UserName(user), subscriptionId, request)))
           .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

/// <summary>Metered usage on one day</summary>
public class DailyUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = Caller.Scheme)] async (int subscriptionId, string? date, ClaimsPrincipal user, SubscriptionService subs) =>
                Results.Ok(await subs.GetUsageAsync(Caller.UserName(user), subscriptionId, date)))
           .Produces<DailyUsageResponse>().WithTags("BillingEndpoints");
    }
}

/// <summary>Staff: add a plan</summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = Caller.Admins, AuthenticationSchemes = Caller.Scheme)] async (CreatePlanRequest request, PlanService plans) =>
            {
                var plan = await plans.CreatePlanAsync(request);
                return Results.Created("api/plans", plan);
            })
           .Produces<PlanDto>(201).WithTags("BillingEndpoints");
    }
}

/// <summary>Staff: price a plan in another currency</summary>
public class CreateCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = Caller.Admins, AuthenticationSchemes = Caller.Scheme)] async (int planId, CreateCurrencyPriceRequest request, PlanService plans) =>
                Results.Created($"api/admin/plans/{planId}/currency-prices", await plans.AddCurrencyPriceAsync(planId, request)))
           .Produces<CurrencyPriceDto>(201).WithTags("BillingEndpoints");
    }
}

/// <summary>Staff: set the date a subscriber is next billed</summary>
public class SetNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = Caller.Admins, AuthenticationSchemes = Caller.Scheme)] async (int subscriptionId, SetNextBillingDateRequest request, SubscriptionService subs) =>
                Results.Ok(await subs.SetNextBillingDateAsync(subscriptionId, request)))
           .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

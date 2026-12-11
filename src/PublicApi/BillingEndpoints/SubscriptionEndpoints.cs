using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// Subscribes the signed-in shopper to a plan (no card details)
/// </summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, ClaimsPrincipal user, MaxioBillingService billing) =>
            {
                var s = await billing.Subscribe(BillingMapping.Caller(user), request.PlanHandle);
                return Results.Created($"api/subscriptions/{s.Id}", BillingMapping.ToDto(s));
            })
            .Produces<SubscriptionDto>(StatusCodes.Status201Created)
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>
/// A shopper's own subscription, with whether anything is owed on it
/// </summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing) =>
                Results.Ok(BillingMapping.ToDto(await billing.GetSubscription(BillingMapping.Caller(user), subscriptionId))))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>
/// Pause, resume, cancel, restart and switch plan for a shopper's own subscription
/// </summary>
public class SubscriptionActionEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        const string scheme = JwtBearerDefaults.AuthenticationScheme;
        app.MapPost("api/subscriptions/{subscriptionId}/pause",
            [Authorize(AuthenticationSchemes = scheme)] async (int subscriptionId, ClaimsPrincipal user, MaxioBillingService b) =>
                Results.Ok(BillingMapping.ToDto(await b.Pause(BillingMapping.Caller(user), subscriptionId))))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");
        app.MapPost("api/subscriptions/{subscriptionId}/resume",
            [Authorize(AuthenticationSchemes = scheme)] async (int subscriptionId, ClaimsPrincipal user, MaxioBillingService b) =>
                Results.Ok(BillingMapping.ToDto(await b.Resume(BillingMapping.Caller(user), subscriptionId))))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = scheme)] async (int subscriptionId, ClaimsPrincipal user, MaxioBillingService b) =>
                Results.Ok(BillingMapping.ToDto(await b.Cancel(BillingMapping.Caller(user), subscriptionId))))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");
        app.MapPost("api/subscriptions/{subscriptionId}/restart",
            [Authorize(AuthenticationSchemes = scheme)] async (int subscriptionId, ClaimsPrincipal user, MaxioBillingService b) =>
                Results.Ok(BillingMapping.ToDto(await b.Restart(BillingMapping.Caller(user), subscriptionId))))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = scheme)] async (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, MaxioBillingService b) =>
                Results.Ok(BillingMapping.ToDto(await b.Switch(BillingMapping.Caller(user), subscriptionId, request.PlanHandle))))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");
    }
}

/// <summary>
/// Metered usage of a shopper's subscription on one day
/// </summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}/usage",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, string? date, ClaimsPrincipal user, MaxioBillingService billing) =>
            {
                var day = BillingMapping.ParseDate(date, "date");
                return Results.Ok(await billing.UsageForDay(BillingMapping.Caller(user), subscriptionId, day));
            })
            .Produces<DayUsage>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>
/// Staff set the date a subscriber is next billed
/// </summary>
public class SetNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, NextBillingDateRequest request, MaxioBillingService billing) =>
            {
                var date = BillingMapping.ParseDate(request.Date, "date");
                return Results.Ok(BillingMapping.ToDto(await billing.SetNextBillingDate(subscriptionId, date)));
            })
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }
}

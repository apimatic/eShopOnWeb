using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public class PlanHandleRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
}

public class NextBillingDateRequest : BaseRequest
{
    public string? Date { get; set; }
}

internal static class Shopper
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
}

/// <summary>A signed-in shopper subscribes to a plan</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = Shopper.Scheme)] async
            (PlanHandleRequest request, ClaimsPrincipal user, SubscriptionService subs, CancellationToken ct) =>
            {
                var sub = await subs.SubscribeAsync(user, request.PlanHandle, ct);
                return Results.Created($"api/subscriptions/{sub.Id}", sub);
            })
            .Produces<SubscriptionDto>(201)
            .WithTags("BillingEndpoints");
    }
}

/// <summary>A shopper sees one of their subscriptions</summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}",
            [Authorize(AuthenticationSchemes = Shopper.Scheme)] async
            (int subscriptionId, ClaimsPrincipal user, SubscriptionService subs, CancellationToken ct) =>
                Results.Ok(await subs.GetAsync(user, subscriptionId, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

public class PauseSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/pause",
            [Authorize(AuthenticationSchemes = Shopper.Scheme)] async
            (int subscriptionId, ClaimsPrincipal user, SubscriptionService subs, CancellationToken ct) =>
                Results.Ok(await subs.PauseAsync(user, subscriptionId, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

public class ResumeSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/resume",
            [Authorize(AuthenticationSchemes = Shopper.Scheme)] async
            (int subscriptionId, ClaimsPrincipal user, SubscriptionService subs, CancellationToken ct) =>
                Results.Ok(await subs.ResumeAsync(user, subscriptionId, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = Shopper.Scheme)] async
            (int subscriptionId, ClaimsPrincipal user, SubscriptionService subs, CancellationToken ct) =>
                Results.Ok(await subs.CancelAsync(user, subscriptionId, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

public class RestartSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/restart",
            [Authorize(AuthenticationSchemes = Shopper.Scheme)] async
            (int subscriptionId, ClaimsPrincipal user, SubscriptionService subs, CancellationToken ct) =>
                Results.Ok(await subs.RestartAsync(user, subscriptionId, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

public class SwitchSubscriptionPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = Shopper.Scheme)] async
            (int subscriptionId, PlanHandleRequest request, ClaimsPrincipal user, SubscriptionService subs, CancellationToken ct) =>
                Results.Ok(await subs.SwitchAsync(user, subscriptionId, request.PlanHandle, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>A shopper sees their metered usage on one day</summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}/usage",
            [Authorize(AuthenticationSchemes = Shopper.Scheme)] async
            (int subscriptionId, string? date, ClaimsPrincipal user, SubscriptionService subs, CancellationToken ct) =>
                Results.Ok(await subs.UsageAsync(user, subscriptionId, date, ct)))
            .Produces<UsageDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Staff set the date a subscriber is next billed</summary>
public class SetNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, NextBillingDateRequest request, SubscriptionService subs, CancellationToken ct) =>
                Results.Ok(await subs.SetNextBillingDateAsync(subscriptionId, request.Date, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

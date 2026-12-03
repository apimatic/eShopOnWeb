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

/// <summary>Subscribe the signed-in shopper to a plan (no card details).</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (PlanRequest request, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
            {
                var sub = await billing.Subscribe(user, request.PlanHandle, ct);
                return Results.Created($"api/subscriptions/{sub.Id}", sub);
            })
            .WithTags("BillingEndpoints");
    }
}

/// <summary>One of the shopper's subscriptions, with <c>paid</c>.</summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (int subscriptionId, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(await billing.GetSubscription(user, subscriptionId, ct)))
            .WithTags("BillingEndpoints");
    }
}

public class PauseSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (int subscriptionId, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(await billing.Pause(user, subscriptionId, ct)))
            .WithTags("BillingEndpoints");
    }
}

public class ResumeSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (int subscriptionId, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(await billing.Resume(user, subscriptionId, ct)))
            .WithTags("BillingEndpoints");
    }
}

public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (int subscriptionId, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(await billing.Cancel(user, subscriptionId, ct)))
            .WithTags("BillingEndpoints");
    }
}

public class RestartSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (int subscriptionId, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(await billing.Restart(user, subscriptionId, ct)))
            .WithTags("BillingEndpoints");
    }
}

public class SwitchSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (int subscriptionId, PlanRequest request, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(await billing.Switch(user, subscriptionId, request.PlanHandle, ct)))
            .WithTags("BillingEndpoints");
    }
}

public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (int subscriptionId, string? date, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(await billing.UsageForDay(user, subscriptionId, date, ct)))
            .WithTags("BillingEndpoints");
    }
}

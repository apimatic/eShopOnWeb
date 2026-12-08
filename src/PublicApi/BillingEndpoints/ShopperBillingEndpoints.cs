using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public class SubscribeRequest
{
    public string? PlanHandle { get; set; }
}

public class SwitchPlanRequest
{
    public string? PlanHandle { get; set; }
}

internal static class BillingHttp
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>The caller's identity always comes from the JWT name claim, never from the request.</summary>
    public static string Buyer(ClaimsPrincipal user) =>
        user.Identity?.Name is { Length: > 0 } n ? n : throw new MaxioBillingException(401, "Sign in to use subscriptions.");

    public static int Id(string raw) =>
        int.TryParse(raw, out var id) && id > 0 ? id : throw new MaxioBillingException(400, "The id must be a positive integer.");
}

public class PlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = BillingHttp.Scheme)] async (MaxioBillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.ListPlans(ct)))
            .Produces<List<PlanDto>>().WithTags("BillingEndpoints");
    }
}

public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = BillingHttp.Scheme)] async (SubscribeRequest request, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
            {
                var dto = await svc.Subscribe(BillingHttp.Buyer(user), request.PlanHandle, ct);
                return Results.Created($"api/subscriptions/{dto.SubscriptionId}", dto);
            }).Produces<SubscriptionDto>(201).WithTags("BillingEndpoints");
    }
}

public class SubscriptionGetEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}",
            [Authorize(AuthenticationSchemes = BillingHttp.Scheme)] async (string subscriptionId, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.GetSubscription(BillingHttp.Buyer(user), BillingHttp.Id(subscriptionId), ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

public class SubscriptionStatusEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/pause",
            [Authorize(AuthenticationSchemes = BillingHttp.Scheme)] async (string subscriptionId, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.Pause(BillingHttp.Buyer(user), BillingHttp.Id(subscriptionId), ct))).Produces<SubscriptionDto>().WithTags("BillingEndpoints");
        app.MapPost("api/subscriptions/{subscriptionId}/resume",
            [Authorize(AuthenticationSchemes = BillingHttp.Scheme)] async (string subscriptionId, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.Resume(BillingHttp.Buyer(user), BillingHttp.Id(subscriptionId), ct))).Produces<SubscriptionDto>().WithTags("BillingEndpoints");
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = BillingHttp.Scheme)] async (string subscriptionId, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.Cancel(BillingHttp.Buyer(user), BillingHttp.Id(subscriptionId), ct))).Produces<SubscriptionDto>().WithTags("BillingEndpoints");
        app.MapPost("api/subscriptions/{subscriptionId}/restart",
            [Authorize(AuthenticationSchemes = BillingHttp.Scheme)] async (string subscriptionId, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.Restart(BillingHttp.Buyer(user), BillingHttp.Id(subscriptionId), ct))).Produces<SubscriptionDto>().WithTags("BillingEndpoints");
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = BillingHttp.Scheme)] async (string subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.Switch(BillingHttp.Buyer(user), BillingHttp.Id(subscriptionId), request.PlanHandle, ct))).Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}/usage",
            [Authorize(AuthenticationSchemes = BillingHttp.Scheme)] async (string subscriptionId, string? date, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.Usage(BillingHttp.Buyer(user), BillingHttp.Id(subscriptionId), date, ct))).Produces<UsageDto>().WithTags("BillingEndpoints");
    }
}

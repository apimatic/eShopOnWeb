using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing.Services;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>Lists the plans a shopper can subscribe to.</summary>
public class PlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (PlanCatalog plans, MaxioGateway maxio, CancellationToken ct) => await BillingResults.RunAsync(async () =>
            {
                maxio.Begin(ct);
                var list = await plans.ListPlansAsync();
                return Results.Ok(new { plans = list.Plans, truncated = list.Truncated });
            }))
            .Produces<PlanList>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Subscribes the signed-in shopper to a plan, without card details.</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, ClaimsPrincipal user, SubscriptionService subs, CancellationToken ct) => await BillingResults.RunAsync(async () =>
            {
                var dto = await subs.SubscribeAsync(user, request.PlanHandle, ct);
                return Results.Created($"api/subscriptions/{dto.Id}", dto);
            }))
            .Produces<SubscriptionDto>(201)
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Shows one of the shopper's subscriptions, including whether anything is still owed.</summary>
public class SubscriptionGetEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, SubscriptionService subs, CancellationToken ct) => await BillingResults.RunAsync(async () =>
                Results.Ok(await subs.GetAsync(user, subscriptionId, ct))))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Pause, resume, cancel and restart a subscription.</summary>
public class SubscriptionStateEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, SubscriptionService subs, CancellationToken ct) => await BillingResults.RunAsync(async () =>
                Results.Ok(await subs.PauseAsync(user, subscriptionId, ct))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, SubscriptionService subs, CancellationToken ct) => await BillingResults.RunAsync(async () =>
                Results.Ok(await subs.ResumeAsync(user, subscriptionId, ct))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, SubscriptionService subs, CancellationToken ct) => await BillingResults.RunAsync(async () =>
                Results.Ok(await subs.CancelAsync(user, subscriptionId, ct))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, SubscriptionService subs, CancellationToken ct) => await BillingResults.RunAsync(async () =>
                Results.Ok(await subs.RestartAsync(user, subscriptionId, ct))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

/// <summary>Switches a subscription (cancelled ones included) to another plan.</summary>
public class SubscriptionSwitchEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, SubscriptionService subs, CancellationToken ct) => await BillingResults.RunAsync(async () =>
                Results.Ok(await subs.SwitchAsync(user, subscriptionId, request.PlanHandle, ct))))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Shows the metered usage of a subscription on a single day.</summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, string? date, ClaimsPrincipal user, SubscriptionService subs, CancellationToken ct) => await BillingResults.RunAsync(async () =>
                Results.Ok(await subs.UsageAsync(user, subscriptionId, date, ct))))
            .Produces<UsageDto>()
            .WithTags("BillingEndpoints");
    }
}

using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;
using static Microsoft.eShopWeb.PublicApi.BillingEndpoints.BillingEndpointSupport;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public class ListPlansResponse
{
    public List<PlanDto> Plans { get; set; } = new();
    /// <summary>True when the plan catalog was too large to read completely.</summary>
    public bool Truncated { get; set; }
}

public class SubscribeRequest
{
    public string? PlanHandle { get; set; }
}

public class SwitchPlanRequest
{
    public string? PlanHandle { get; set; }
}

/// <summary>Lists the plans a shopper can subscribe to</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = ShopperScheme)] async (MaxioGateway gateway, CancellationToken ct) =>
                await RunAsync(async () =>
                {
                    var (plans, truncated) = await gateway.ListPlansAsync(ct);
                    return Results.Ok(new ListPlansResponse { Plans = plans, Truncated = truncated });
                }))
            .Produces<ListPlansResponse>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Subscribes the signed-in shopper to a plan (no card details)</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = ShopperScheme)] async (SubscribeRequest request, ClaimsPrincipal user, MaxioGateway gateway, CancellationToken ct) =>
                await RunAsync(user, async shopper =>
                {
                    var sub = await gateway.SubscribeAsync(shopper, request.PlanHandle, ct);
                    return Results.Created($"api/subscriptions/{sub.Id}", sub);
                }))
            .Produces<SubscriptionDto>(StatusCodes.Status201Created)
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Shows one of the shopper's subscriptions, including whether it is paid</summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}",
            [Authorize(AuthenticationSchemes = ShopperScheme)] async (int subscriptionId, ClaimsPrincipal user, MaxioGateway gateway, CancellationToken ct) =>
                await RunAsync(user, async shopper => Results.Ok(await gateway.GetSubscriptionAsync(shopper, subscriptionId, ct))))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Pauses a subscription</summary>
public class PauseSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/pause",
            [Authorize(AuthenticationSchemes = ShopperScheme)] async (int subscriptionId, ClaimsPrincipal user, MaxioGateway gateway, CancellationToken ct) =>
                await RunAsync(user, async shopper => Results.Ok(await gateway.PauseAsync(shopper, subscriptionId, ct))))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Resumes a paused subscription</summary>
public class ResumeSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/resume",
            [Authorize(AuthenticationSchemes = ShopperScheme)] async (int subscriptionId, ClaimsPrincipal user, MaxioGateway gateway, CancellationToken ct) =>
                await RunAsync(user, async shopper => Results.Ok(await gateway.ResumeAsync(shopper, subscriptionId, ct))))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Cancels a subscription</summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = ShopperScheme)] async (int subscriptionId, ClaimsPrincipal user, MaxioGateway gateway, CancellationToken ct) =>
                await RunAsync(user, async shopper => Results.Ok(await gateway.CancelAsync(shopper, subscriptionId, ct))))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Restarts a cancelled subscription</summary>
public class RestartSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/restart",
            [Authorize(AuthenticationSchemes = ShopperScheme)] async (int subscriptionId, ClaimsPrincipal user, MaxioGateway gateway, CancellationToken ct) =>
                await RunAsync(user, async shopper => Results.Ok(await gateway.RestartAsync(shopper, subscriptionId, ct))))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Switches a subscription (in any state) to another plan</summary>
public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = ShopperScheme)] async (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, MaxioGateway gateway, CancellationToken ct) =>
                await RunAsync(user, async shopper => Results.Ok(await gateway.SwitchPlanAsync(shopper, subscriptionId, request.PlanHandle, ct))))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Metered usage on one day</summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}/usage",
            [Authorize(AuthenticationSchemes = ShopperScheme)] async (int subscriptionId, string? date, ClaimsPrincipal user, MaxioGateway gateway, CancellationToken ct) =>
                await RunAsync(user, async shopper =>
                {
                    if (!TryParseDate(date, out var day)) return Error(400, "date must be a calendar date in the form YYYY-MM-DD.");
                    return Results.Ok(await gateway.GetUsageAsync(shopper, subscriptionId, day, ct));
                }))
            .Produces<UsageDto>()
            .WithTags("BillingEndpoints");
    }
}

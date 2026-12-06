using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.MaxioEndpoints;

internal static class Shopper
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>The caller's identity, from the JWT.</summary>
    public static string Name(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.Name) ?? user.Identity?.Name ?? throw new MaxioProblemException(401, "The token carries no user name.");
}

public record SubscribeRequest(string? PlanHandle);
public record SwitchPlanRequest(string? PlanHandle);

/// <summary>Lists the plans a shopper can subscribe to</summary>
public class PlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = Shopper.Scheme)] async (MaxioBilling billing, CancellationToken ct) =>
                await HandleAsync(billing, ct))
            .Produces<PlanListDto>()
            .WithTags("MaxioEndpoints");
    }

    public async Task<IResult> HandleAsync(MaxioBilling billing, CancellationToken ct) =>
        Results.Ok(await billing.ListPlans(ct));
}

/// <summary>Subscribes the signed-in shopper to a plan, with no card details</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = Shopper.Scheme)] async (SubscribeRequest request, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                await HandleAsync(request, user, billing, ct))
            .Produces<SubscriptionDto>(StatusCodes.Status201Created)
            .WithTags("MaxioEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct)
    {
        var sub = await billing.Subscribe(Shopper.Name(user), request.PlanHandle, ct);
        return Results.Created($"api/subscriptions/{sub.Id}", sub);
    }
}

/// <summary>Shows one of the shopper's subscriptions</summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}",
            [Authorize(AuthenticationSchemes = Shopper.Scheme)] async (int subscriptionId, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                await HandleAsync(subscriptionId, user, billing, ct))
            .Produces<SubscriptionDto>()
            .WithTags("MaxioEndpoints");
    }

    public async Task<IResult> HandleAsync(int subscriptionId, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
        Results.Ok(await billing.GetSubscription(Shopper.Name(user), subscriptionId, ct));
}

/// <summary>Pauses a subscription</summary>
public class PauseSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/pause",
            [Authorize(AuthenticationSchemes = Shopper.Scheme)] async (int subscriptionId, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                await HandleAsync(subscriptionId, user, billing, ct))
            .Produces<SubscriptionDto>()
            .WithTags("MaxioEndpoints");
    }

    public async Task<IResult> HandleAsync(int subscriptionId, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
        Results.Ok(await billing.Pause(Shopper.Name(user), subscriptionId, ct));
}

/// <summary>Resumes a paused subscription</summary>
public class ResumeSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/resume",
            [Authorize(AuthenticationSchemes = Shopper.Scheme)] async (int subscriptionId, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                await HandleAsync(subscriptionId, user, billing, ct))
            .Produces<SubscriptionDto>()
            .WithTags("MaxioEndpoints");
    }

    public async Task<IResult> HandleAsync(int subscriptionId, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
        Results.Ok(await billing.Resume(Shopper.Name(user), subscriptionId, ct));
}

/// <summary>Cancels a subscription</summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = Shopper.Scheme)] async (int subscriptionId, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                await HandleAsync(subscriptionId, user, billing, ct))
            .Produces<SubscriptionDto>()
            .WithTags("MaxioEndpoints");
    }

    public async Task<IResult> HandleAsync(int subscriptionId, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
        Results.Ok(await billing.Cancel(Shopper.Name(user), subscriptionId, ct));
}

/// <summary>Restarts a cancelled subscription</summary>
public class RestartSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/restart",
            [Authorize(AuthenticationSchemes = Shopper.Scheme)] async (int subscriptionId, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                await HandleAsync(subscriptionId, user, billing, ct))
            .Produces<SubscriptionDto>()
            .WithTags("MaxioEndpoints");
    }

    public async Task<IResult> HandleAsync(int subscriptionId, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
        Results.Ok(await billing.Restart(Shopper.Name(user), subscriptionId, ct));
}

/// <summary>Switches a subscription to another plan</summary>
public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = Shopper.Scheme)] async (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                await HandleAsync(subscriptionId, request, user, billing, ct))
            .Produces<SubscriptionDto>()
            .WithTags("MaxioEndpoints");
    }

    public async Task<IResult> HandleAsync(int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
        Results.Ok(await billing.Switch(Shopper.Name(user), subscriptionId, request.PlanHandle, ct));
}

/// <summary>Shows the metered usage recorded on one day</summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}/usage",
            [Authorize(AuthenticationSchemes = Shopper.Scheme)] async (int subscriptionId, string? date, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                await HandleAsync(subscriptionId, date, user, billing, ct))
            .Produces<UsageDto>()
            .WithTags("MaxioEndpoints");
    }

    public async Task<IResult> HandleAsync(int subscriptionId, string? date, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
        Results.Ok(await billing.Usage(Shopper.Name(user), subscriptionId, date, ct));
}

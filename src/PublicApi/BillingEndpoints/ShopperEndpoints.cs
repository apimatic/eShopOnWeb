using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>What a shopper endpoint needs: who is calling (from the JWT), the subscription, and an optional value.</summary>
public record ShopperCall(string User, int SubscriptionId = 0, string? Value = null);

internal static class ShopperAuth
{
    public static string UserName(ClaimsPrincipal principal) => principal.Identity?.Name ?? string.Empty;
}

/// <summary>Lists the plans a shopper can subscribe to</summary>
public class ListPlansEndpoint : IEndpoint<IResult, ShopperCall, BillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                await HandleAsync(new ShopperCall(ShopperAuth.UserName(user)), billing, ct))
            .Produces<PlanListDto>()
            .WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(ShopperCall request, BillingService billing) => HandleAsync(request, billing, default);

    public async Task<IResult> HandleAsync(ShopperCall request, BillingService billing, CancellationToken ct)
        => Results.Ok(await billing.ListPlansAsync(ct));
}

/// <summary>Subscribes the signed-in shopper to a plan (no card details)</summary>
public class SubscribeEndpoint : IEndpoint<IResult, ShopperCall, BillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequestBody body, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                await HandleAsync(new ShopperCall(ShopperAuth.UserName(user), 0, body?.PlanHandle), billing, ct))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(ShopperCall request, BillingService billing) => HandleAsync(request, billing, default);

    public async Task<IResult> HandleAsync(ShopperCall request, BillingService billing, CancellationToken ct)
    {
        var sub = await billing.SubscribeAsync(request.User, request.Value, ct);
        return Results.Created($"api/subscriptions/{sub.Id}", sub);
    }
}

/// <summary>Shows one of the shopper's subscriptions, including whether it is paid</summary>
public class GetSubscriptionEndpoint : IEndpoint<IResult, ShopperCall, BillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                await HandleAsync(new ShopperCall(ShopperAuth.UserName(user), subscriptionId), billing, ct))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(ShopperCall request, BillingService billing) => HandleAsync(request, billing, default);

    public async Task<IResult> HandleAsync(ShopperCall request, BillingService billing, CancellationToken ct)
        => Results.Ok(await billing.GetSubscriptionAsync(request.User, request.SubscriptionId, ct));
}

/// <summary>Pauses a subscription</summary>
public class PauseSubscriptionEndpoint : IEndpoint<IResult, ShopperCall, BillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/pause",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                await HandleAsync(new ShopperCall(ShopperAuth.UserName(user), subscriptionId), billing, ct))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(ShopperCall request, BillingService billing) => HandleAsync(request, billing, default);

    public async Task<IResult> HandleAsync(ShopperCall request, BillingService billing, CancellationToken ct)
        => Results.Ok(await billing.PauseAsync(request.User, request.SubscriptionId, ct));
}

/// <summary>Resumes a paused subscription</summary>
public class ResumeSubscriptionEndpoint : IEndpoint<IResult, ShopperCall, BillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/resume",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                await HandleAsync(new ShopperCall(ShopperAuth.UserName(user), subscriptionId), billing, ct))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(ShopperCall request, BillingService billing) => HandleAsync(request, billing, default);

    public async Task<IResult> HandleAsync(ShopperCall request, BillingService billing, CancellationToken ct)
        => Results.Ok(await billing.ResumeAsync(request.User, request.SubscriptionId, ct));
}

/// <summary>Cancels a subscription</summary>
public class CancelSubscriptionEndpoint : IEndpoint<IResult, ShopperCall, BillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                await HandleAsync(new ShopperCall(ShopperAuth.UserName(user), subscriptionId), billing, ct))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(ShopperCall request, BillingService billing) => HandleAsync(request, billing, default);

    public async Task<IResult> HandleAsync(ShopperCall request, BillingService billing, CancellationToken ct)
        => Results.Ok(await billing.CancelAsync(request.User, request.SubscriptionId, ct));
}

/// <summary>Restarts a cancelled subscription</summary>
public class RestartSubscriptionEndpoint : IEndpoint<IResult, ShopperCall, BillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/restart",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                await HandleAsync(new ShopperCall(ShopperAuth.UserName(user), subscriptionId), billing, ct))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(ShopperCall request, BillingService billing) => HandleAsync(request, billing, default);

    public async Task<IResult> HandleAsync(ShopperCall request, BillingService billing, CancellationToken ct)
        => Results.Ok(await billing.RestartAsync(request.User, request.SubscriptionId, ct));
}

/// <summary>Switches a subscription to another plan</summary>
public class SwitchPlanEndpoint : IEndpoint<IResult, ShopperCall, BillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SubscribeRequestBody body, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                await HandleAsync(new ShopperCall(ShopperAuth.UserName(user), subscriptionId, body?.PlanHandle), billing, ct))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(ShopperCall request, BillingService billing) => HandleAsync(request, billing, default);

    public async Task<IResult> HandleAsync(ShopperCall request, BillingService billing, CancellationToken ct)
        => Results.Ok(await billing.SwitchAsync(request.User, request.SubscriptionId, request.Value, ct));
}

/// <summary>Shows the metered usage of a subscription on one day</summary>
public class SubscriptionUsageEndpoint : IEndpoint<IResult, ShopperCall, BillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}/usage",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, string? date, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                await HandleAsync(new ShopperCall(ShopperAuth.UserName(user), subscriptionId, date), billing, ct))
            .Produces<UsageDayDto>()
            .WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(ShopperCall request, BillingService billing) => HandleAsync(request, billing, default);

    public async Task<IResult> HandleAsync(ShopperCall request, BillingService billing, CancellationToken ct)
        => Results.Ok(await billing.UsageForDayAsync(request.User, request.SubscriptionId, request.Value, ct));
}

using System;
using System.Threading;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal static class SubscriptionEndpointHelpers
{
    public const string Tag = "SubscriptionEndpoints";
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;

    public static async Task<IResult> RunAsync(System.Security.Claims.ClaimsPrincipal principal, Func<string, Task<IResult>> action)
    {
        var name = principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name)) return Results.Unauthorized();
        try
        {
            return await action(name);
        }
        catch (SubscriptionFailure ex)
        {
            return Results.Json(new ErrorDetails { StatusCode = ex.Status, Message = ex.Message }, statusCode: ex.Status);
        }
    }
}

/// <summary>Lists the plans of the configured product family.</summary>
public class SubscriptionPlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = SubscriptionEndpointHelpers.Scheme)] (
                System.Security.Claims.ClaimsPrincipal user, SubscriptionService service, CancellationToken ct) =>
                SubscriptionEndpointHelpers.RunAsync(user, async _ => Results.Ok(await service.ListPlansAsync(ct))))
            .Produces<PlanListDto>()
            .WithTags(SubscriptionEndpointHelpers.Tag);
    }
}

/// <summary>Subscribes the caller to a plan.</summary>
public class CreateSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = SubscriptionEndpointHelpers.Scheme)] (
                PlanSelectionRequest request, System.Security.Claims.ClaimsPrincipal user, SubscriptionService service, CancellationToken ct) =>
                SubscriptionEndpointHelpers.RunAsync(user, async name =>
                {
                    var (sub, created) = await service.SubscribeAsync(name, request.Resolve(), ct);
                    return created ? Results.Created($"api/my-subscriptions", sub) : Results.Ok(sub);
                }))
            .Produces<SubscriptionDto>(StatusCodes.Status201Created)
            .WithTags(SubscriptionEndpointHelpers.Tag);
    }
}

/// <summary>Lists the caller's subscriptions.</summary>
public class MySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = SubscriptionEndpointHelpers.Scheme)] (
                System.Security.Claims.ClaimsPrincipal user, SubscriptionService service, CancellationToken ct) =>
                SubscriptionEndpointHelpers.RunAsync(user, async name => Results.Ok(await service.ListMineAsync(name, ct))))
            .Produces<SubscriptionListDto>()
            .WithTags(SubscriptionEndpointHelpers.Tag);
    }
}

/// <summary>Moves one of the caller's subscriptions to another plan.</summary>
public class SwitchSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = SubscriptionEndpointHelpers.Scheme)] (
                int subscriptionId, PlanSelectionRequest request, System.Security.Claims.ClaimsPrincipal user,
                SubscriptionService service, CancellationToken ct) =>
                SubscriptionEndpointHelpers.RunAsync(user, async name =>
                    Results.Ok(await service.SwitchAsync(name, subscriptionId, request.Resolve(), ct))))
            .Produces<SubscriptionDto>()
            .WithTags(SubscriptionEndpointHelpers.Tag);
    }
}

/// <summary>Cancels one of the caller's subscriptions.</summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = SubscriptionEndpointHelpers.Scheme)] (
                int subscriptionId, System.Security.Claims.ClaimsPrincipal user, SubscriptionService service, CancellationToken ct) =>
                SubscriptionEndpointHelpers.RunAsync(user, async name =>
                    Results.Ok(await service.CancelAsync(name, subscriptionId, ct))))
            .Produces<SubscriptionDto>()
            .WithTags(SubscriptionEndpointHelpers.Tag);
    }
}

using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscribeRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
}

public class SwitchPlanRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
}

public class SubscriptionResponse : BaseResponse
{
    public SubscriptionResponse(Guid correlationId) : base(correlationId) { }
    public SubscriptionResponse() { }
    public SubscriptionDto? Subscription { get; set; }
}

public class MySubscriptionsResponse : BaseResponse
{
    public MySubscriptionsResponse(Guid correlationId) : base(correlationId) { }
    public MySubscriptionsResponse() { }
    public List<SubscriptionDto> Subscriptions { get; set; } = new();
    public bool Truncated { get; set; }
    public int? NextPage { get; set; }
}

internal static class Auth
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
}

/// <summary>Subscribes the caller to a plan</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = Auth.Scheme)]
            async (SubscribeRequest request, ClaimsPrincipal user, UserManager<ApplicationUser> users, ISubscriptionService service)
                => await HandleAsync(request, user, users, service))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    private async Task<IResult> HandleAsync(SubscribeRequest request, ClaimsPrincipal principal, UserManager<ApplicationUser> users, ISubscriptionService service)
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle))
            return Results.BadRequest(new { message = "planHandle is required." });
        var caller = await CallerResolver.ResolveAsync(principal, users);
        if (caller is null) return Results.Unauthorized();
        var sub = await service.SubscribeAsync(caller, request.PlanHandle);
        return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = sub });
    }
}

/// <summary>Lists the caller's own subscriptions</summary>
public class MySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = Auth.Scheme)]
            async (ClaimsPrincipal user, UserManager<ApplicationUser> users, ISubscriptionService service, CancellationToken ct)
                => await HandleAsync(user, users, service, ct))
            .Produces<MySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    private async Task<IResult> HandleAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> users, ISubscriptionService service, CancellationToken ct)
    {
        var caller = await CallerResolver.ResolveAsync(principal, users);
        if (caller is null) return Results.Unauthorized();
        var r = await service.ListMineAsync(caller, ct);
        return Results.Ok(new MySubscriptionsResponse(Guid.NewGuid())
        {
            Subscriptions = r.Items, Truncated = r.Truncated, NextPage = r.NextPage
        });
    }
}

/// <summary>Switches one of the caller's subscriptions to another plan</summary>
public class SwitchSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = Auth.Scheme)]
            async (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, UserManager<ApplicationUser> users, ISubscriptionService service)
                => await HandleAsync((subscriptionId, request), user, users, service))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    private async Task<IResult> HandleAsync((int, SwitchPlanRequest) input, ClaimsPrincipal principal, UserManager<ApplicationUser> users, ISubscriptionService service)
    {
        var (id, request) = input;
        if (string.IsNullOrWhiteSpace(request.PlanHandle))
            return Results.BadRequest(new { message = "planHandle is required." });
        var caller = await CallerResolver.ResolveAsync(principal, users);
        if (caller is null) return Results.Unauthorized();
        var sub = await service.SwitchAsync(caller, id, request.PlanHandle);
        return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = sub });
    }
}

/// <summary>Cancels one of the caller's subscriptions</summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = Auth.Scheme)]
            async (int subscriptionId, ClaimsPrincipal user, UserManager<ApplicationUser> users, ISubscriptionService service)
                => await HandleAsync(subscriptionId, user, users, service))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    private async Task<IResult> HandleAsync(int subscriptionId, ClaimsPrincipal principal, UserManager<ApplicationUser> users, ISubscriptionService service)
    {
        var caller = await CallerResolver.ResolveAsync(principal, users);
        if (caller is null) return Results.Unauthorized();
        var sub = await service.CancelAsync(caller, subscriptionId);
        return Results.Ok(new SubscriptionResponse(Guid.NewGuid()) { Subscription = sub });
    }
}

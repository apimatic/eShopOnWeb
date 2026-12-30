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

public class ListSubscriptionPlansResponse : BaseResponse
{
    public List<PlanDto> Plans { get; set; } = new();
    /// <summary>False when the plan list was cut short.</summary>
    public bool IsComplete { get; set; } = true;
}

public class SubscriptionResponse : BaseResponse
{
    public SubscriptionDto Subscription { get; set; } = new();
}

public class ListMySubscriptionsResponse : BaseResponse
{
    public List<SubscriptionDto> Subscriptions { get; set; } = new();
    /// <summary>False when the list was cut short.</summary>
    public bool IsComplete { get; set; } = true;
}

public record SubscribeRequest(string PlanHandle);
public record SwitchPlanRequest(string PlanHandle);

internal static class CallerIdentity
{
    public static string UserName(ClaimsPrincipal user) => user.FindFirst(ClaimTypes.Name)?.Value ?? user.Identity?.Name
        ?? throw new SubscriptionException(SubscriptionFailure.BadRequest, "Caller identity missing from token.");
}

/// <summary>List plans on offer</summary>
public class ListSubscriptionPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService service, CancellationToken ct) => await HandleAsync(service, ct))
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ISubscriptionService service, CancellationToken ct)
    {
        var plans = await service.ListPlansAsync(ct);
        return Results.Ok(new ListSubscriptionPlansResponse { Plans = new(plans.Plans), IsComplete = plans.IsComplete });
    }
}

/// <summary>Subscribe the caller to a plan</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, ClaimsPrincipal user, ISubscriptionService service,
                UserManager<ApplicationUser> users, CancellationToken ct) => await HandleAsync(request, user, service, users, ct))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, ClaimsPrincipal user, ISubscriptionService service,
        UserManager<ApplicationUser> users, CancellationToken ct)
    {
        var userName = CallerIdentity.UserName(user);
        var appUser = await users.FindByNameAsync(userName);
        var email = appUser?.Email ?? (userName.Contains('@') ? userName : $"{userName}@eshop.invalid");
        var sub = await service.SubscribeAsync(new SubscriberIdentity(userName, email), request.PlanHandle, ct);
        return Results.Ok(new SubscriptionResponse { Subscription = sub });
    }
}

/// <summary>List the caller's subscriptions</summary>
public class ListMySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct) => await HandleAsync(user, service, ct))
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct)
    {
        var list = await service.ListMySubscriptionsAsync(CallerIdentity.UserName(user), ct);
        return Results.Ok(new ListMySubscriptionsResponse { Subscriptions = new(list.Subscriptions), IsComplete = list.IsComplete });
    }
}

/// <summary>Move a subscription to another plan</summary>
public class SwitchSubscriptionPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, ISubscriptionService service,
                CancellationToken ct) => await HandleAsync(subscriptionId, request, user, service, ct))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user,
        ISubscriptionService service, CancellationToken ct)
    {
        var sub = await service.SwitchPlanAsync(CallerIdentity.UserName(user), subscriptionId, request.PlanHandle, ct);
        return Results.Ok(new SubscriptionResponse { Subscription = sub });
    }
}

/// <summary>Cancel a subscription</summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct)
                => await HandleAsync(subscriptionId, user, service, ct))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(int subscriptionId, ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct)
    {
        var sub = await service.CancelAsync(CallerIdentity.UserName(user), subscriptionId, ct);
        return Results.Ok(new SubscriptionResponse { Subscription = sub });
    }
}

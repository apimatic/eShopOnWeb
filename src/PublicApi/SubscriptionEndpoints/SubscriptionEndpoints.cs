using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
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

public class SwitchSubscriptionRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
}

public class SubscriptionResponse : BaseResponse
{
    public SubscriptionResponse(System.Guid correlationId) : base(correlationId) { }
    public SubscriptionResponse() { }
    public SubscriptionDto Subscription { get; set; } = new();
}

public class ListMySubscriptionsResponse : BaseResponse
{
    public ListMySubscriptionsResponse(System.Guid correlationId) : base(correlationId) { }
    public ListMySubscriptionsResponse() { }
    public List<SubscriptionDto> Subscriptions { get; set; } = new();
}

/// <summary>
/// Subscribe the authenticated user to a plan
/// </summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, ClaimsPrincipal user, UserManager<ApplicationUser> userManager, ISubscriptionService service) =>
            {
                var caller = await SubscriptionCallerResolver.ResolveAsync(user, userManager);
                // Writes run on the call budget only: a hang-up never cuts one after Maxio may have acted.
                var sub = await service.SubscribeAsync(caller, request.PlanHandle ?? "", CancellationToken.None);
                return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = sub });
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>
/// List the authenticated user's subscriptions
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, UserManager<ApplicationUser> userManager, ISubscriptionService service, CancellationToken ct) =>
            {
                var caller = await SubscriptionCallerResolver.ResolveAsync(user, userManager);
                var subs = await service.GetMySubscriptionsAsync(caller, ct);
                return Results.Ok(new ListMySubscriptionsResponse(System.Guid.NewGuid()) { Subscriptions = new List<SubscriptionDto>(subs) });
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>
/// Switch one of the authenticated user's subscriptions to another plan
/// </summary>
public class SwitchSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchSubscriptionRequest request, ClaimsPrincipal user, UserManager<ApplicationUser> userManager, ISubscriptionService service) =>
            {
                var caller = await SubscriptionCallerResolver.ResolveAsync(user, userManager);
                var sub = await service.SwitchPlanAsync(caller, subscriptionId, request.PlanHandle ?? "", CancellationToken.None);
                return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = sub });
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>
/// Cancel one of the authenticated user's subscriptions
/// </summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, UserManager<ApplicationUser> userManager, ISubscriptionService service) =>
            {
                var caller = await SubscriptionCallerResolver.ResolveAsync(user, userManager);
                var sub = await service.CancelAsync(caller, subscriptionId, CancellationToken.None);
                return Results.Ok(new SubscriptionResponse(System.Guid.NewGuid()) { Subscription = sub });
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

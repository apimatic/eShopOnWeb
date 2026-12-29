using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Lists the subscription plans (Maxio products) on offer.</summary>
public class SubscriptionPlansListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService subs, CancellationToken ct) =>
                await SubscriptionEndpointSupport.RunAsync(async () => await subs.ListPlansAsync(ct),
                    c => Results.Ok(new { plans = c.Plans, isComplete = c.IsComplete })))
            .Produces<PlanCatalog>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Subscribes the caller to a plan.</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (PlanHandleRequest request, HttpContext http, ISubscriptionService subs,
                UserManager<ApplicationUser> users, CancellationToken ct) =>
            {
                var caller = await SubscriptionEndpointSupport.GetCallerAsync(http, users);
                if (caller is null) return SubscriptionEndpointSupport.Unauthorized();
                return await SubscriptionEndpointSupport.RunAsync(
                    () => subs.SubscribeAsync(caller, request.PlanHandle ?? string.Empty, ct));
            })
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Lists the caller's own subscriptions.</summary>
public class MySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext http, ISubscriptionService subs, UserManager<ApplicationUser> users, CancellationToken ct) =>
            {
                var caller = await SubscriptionEndpointSupport.GetCallerAsync(http, users);
                if (caller is null) return SubscriptionEndpointSupport.Unauthorized();
                return await SubscriptionEndpointSupport.RunAsync(async () => await subs.ListMineAsync(caller, ct),
                    list => Results.Ok(new { subscriptions = list }));
            })
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Moves one of the caller's subscriptions to another plan.</summary>
public class SwitchSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, PlanHandleRequest request, HttpContext http, ISubscriptionService subs,
                UserManager<ApplicationUser> users, CancellationToken ct) =>
            {
                var caller = await SubscriptionEndpointSupport.GetCallerAsync(http, users);
                if (caller is null) return SubscriptionEndpointSupport.Unauthorized();
                return await SubscriptionEndpointSupport.RunAsync(
                    () => subs.SwitchAsync(caller, subscriptionId, request.PlanHandle ?? string.Empty, ct));
            })
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Cancels one of the caller's subscriptions.</summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, HttpContext http, ISubscriptionService subs,
                UserManager<ApplicationUser> users, CancellationToken ct) =>
            {
                var caller = await SubscriptionEndpointSupport.GetCallerAsync(http, users);
                if (caller is null) return SubscriptionEndpointSupport.Unauthorized();
                return await SubscriptionEndpointSupport.RunAsync(
                    () => subs.CancelAsync(caller, subscriptionId, ct));
            })
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }
}

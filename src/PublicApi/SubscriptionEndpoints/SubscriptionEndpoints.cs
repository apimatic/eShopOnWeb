using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Lists the plans the configured Maxio product family offers.</summary>
public class SubscriptionPlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService service, HttpContext http, CancellationToken ct) =>
            {
                try { return Results.Ok(await service.GetPlansAsync(ct)); }
                catch (SubscriptionException) { return Results.Problem("The billing system is unavailable.", statusCode: 503); }
            })
            .Produces<SubscriptionPlanCatalog>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Subscribes the caller to a plan (idempotent).</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscriptionPlanRequest? request, ClaimsPrincipal user, UserManager<ApplicationUser> userManager,
                ISubscriptionService service, HttpContext http) =>
                await SubscriptionEndpointSupport.RunAsync(user, userManager, http,
                    async id => Results.Ok(await service.SubscribeAsync(id, request?.PlanHandle, http.RequestAborted))))
            .Produces<SubscriptionView>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Lists the caller's subscriptions.</summary>
public class MySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, UserManager<ApplicationUser> userManager, ISubscriptionService service, HttpContext http) =>
                await SubscriptionEndpointSupport.RunAsync(user, userManager, http,
                    async id => Results.Ok(await service.GetMySubscriptionsAsync(id, http.RequestAborted))))
            .Produces<SubscriptionView[]>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Moves one of the caller's subscriptions to another plan.</summary>
public class SwitchSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SubscriptionPlanRequest? request, ClaimsPrincipal user, UserManager<ApplicationUser> userManager,
                ISubscriptionService service, HttpContext http) =>
                await SubscriptionEndpointSupport.RunAsync(user, userManager, http,
                    async id => Results.Ok(await service.SwitchPlanAsync(id, subscriptionId, request?.PlanHandle ?? string.Empty, http.RequestAborted))))
            .Produces<SubscriptionView>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Cancels one of the caller's subscriptions.</summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, UserManager<ApplicationUser> userManager,
                ISubscriptionService service, HttpContext http) =>
                await SubscriptionEndpointSupport.RunAsync(user, userManager, http,
                    async id => Results.Ok(await service.CancelAsync(id, subscriptionId, http.RequestAborted))))
            .Produces<SubscriptionView>()
            .WithTags("SubscriptionEndpoints");
    }
}

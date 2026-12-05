using System.Collections.Generic;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

internal static class BillingAuth
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
}

/// <summary>Lists the plans a shopper can subscribe to</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] (HttpContext http, MaxioBillingService billing) =>
                BillingEndpointSupport.Run(http, ct => billing.ListPlans(ct)))
            .Produces<List<PlanDto>>().WithTags("BillingEndpoints");
}

/// <summary>Subscribes the signed-in shopper to a plan, without card details</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] (HttpContext http, ClaimsPrincipal user, SubscribeRequest request, MaxioBillingService billing) =>
                BillingEndpointSupport.Run(http, ct => billing.Subscribe(BillingEndpointSupport.Username(user), request.PlanHandle, ct), 201))
            .Produces<SubscriptionDto>(201).WithTags("BillingEndpoints");
}

/// <summary>Shows one of the shopper's subscriptions</summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] (HttpContext http, ClaimsPrincipal user, int subscriptionId, MaxioBillingService billing) =>
                BillingEndpointSupport.Run(http, ct => billing.Get(BillingEndpointSupport.Username(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

/// <summary>Pauses a subscription</summary>
public class PauseSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] (HttpContext http, ClaimsPrincipal user, int subscriptionId, MaxioBillingService billing) =>
                BillingEndpointSupport.Run(http, ct => billing.Pause(BillingEndpointSupport.Username(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

/// <summary>Resumes a paused subscription</summary>
public class ResumeSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] (HttpContext http, ClaimsPrincipal user, int subscriptionId, MaxioBillingService billing) =>
                BillingEndpointSupport.Run(http, ct => billing.Resume(BillingEndpointSupport.Username(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

/// <summary>Cancels a subscription</summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] (HttpContext http, ClaimsPrincipal user, int subscriptionId, MaxioBillingService billing) =>
                BillingEndpointSupport.Run(http, ct => billing.Cancel(BillingEndpointSupport.Username(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

/// <summary>Restarts a cancelled subscription</summary>
public class RestartSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] (HttpContext http, ClaimsPrincipal user, int subscriptionId, MaxioBillingService billing) =>
                BillingEndpointSupport.Run(http, ct => billing.Restart(BillingEndpointSupport.Username(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

/// <summary>Switches a subscription (cancelled ones included) to another plan</summary>
public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] (HttpContext http, ClaimsPrincipal user, int subscriptionId, SwitchPlanRequest request, MaxioBillingService billing) =>
                BillingEndpointSupport.Run(http, ct => billing.Switch(BillingEndpointSupport.Username(user), subscriptionId, request.PlanHandle, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

/// <summary>Metered usage of a subscription on one day</summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] (HttpContext http, ClaimsPrincipal user, int subscriptionId, string? date, MaxioBillingService billing) =>
                BillingEndpointSupport.Run(http, ct => billing.Usage(BillingEndpointSupport.Username(user), subscriptionId, date, ct)))
            .Produces<UsageDto>().WithTags("BillingEndpoints");
}

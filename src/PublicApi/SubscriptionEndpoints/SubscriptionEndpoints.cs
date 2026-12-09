using Microsoft.AspNetCore.Http;
using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Subscribe to a plan.</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (SubscribeRequestBody body, ClaimsPrincipal user, IBillingService billing, CancellationToken ct) =>
                BillingEndpointSupport.Run(() => billing.SubscribeAsync(user.Caller(), body.PlanHandle, ct), 201))
           .WithTags("SubscriptionEndpoints");
}

/// <summary>Reads one of the caller's subscriptions.</summary>
public class SubscriptionGetEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscriptions/{subscriptionId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (int subscriptionId, ClaimsPrincipal user, IBillingService billing, CancellationToken ct) =>
                BillingEndpointSupport.Run(() => billing.GetAsync(user.Caller(), subscriptionId, ct)))
           .WithTags("SubscriptionEndpoints");
}

public class SubscriptionPauseEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId}/pause",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (int subscriptionId, ClaimsPrincipal user, IBillingService billing, CancellationToken ct) =>
                BillingEndpointSupport.Run(() => billing.PauseAsync(user.Caller(), subscriptionId, ct)))
           .WithTags("SubscriptionEndpoints");
}

public class SubscriptionResumeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId}/resume",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (int subscriptionId, ClaimsPrincipal user, IBillingService billing, CancellationToken ct) =>
                BillingEndpointSupport.Run(() => billing.ResumeAsync(user.Caller(), subscriptionId, ct)))
           .WithTags("SubscriptionEndpoints");
}

public class SubscriptionCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (int subscriptionId, ClaimsPrincipal user, IBillingService billing, CancellationToken ct) =>
                BillingEndpointSupport.Run(() => billing.CancelAsync(user.Caller(), subscriptionId, null, ct)))
           .WithTags("SubscriptionEndpoints");
}

public class SubscriptionRestartEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId}/restart",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (int subscriptionId, ClaimsPrincipal user, IBillingService billing, CancellationToken ct) =>
                BillingEndpointSupport.Run(() => billing.RestartAsync(user.Caller(), subscriptionId, ct)))
           .WithTags("SubscriptionEndpoints");
}

public class SubscriptionSwitchEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (int subscriptionId, SubscribeRequestBody body, ClaimsPrincipal user, IBillingService billing, CancellationToken ct) =>
                BillingEndpointSupport.Run(() => billing.SwitchAsync(user.Caller(), subscriptionId, body.PlanHandle, ct)))
           .WithTags("SubscriptionEndpoints");
}

public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscriptions/{subscriptionId}/usage",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (int subscriptionId, string? date, ClaimsPrincipal user, IBillingService billing, CancellationToken ct) =>
                BillingEndpointSupport.Run(() => billing.GetUsageAsync(user.Caller(), subscriptionId, date, ct)))
           .WithTags("SubscriptionEndpoints");
}

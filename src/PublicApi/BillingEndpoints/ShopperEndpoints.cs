using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>Lists the plans a shopper can subscribe to</summary>
public class PlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (MaxioBillingService billing, CancellationToken ct) =>
                await BillingResults.Run(() => billing.ListPlans(ct)))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Subscribes the signed-in shopper to a plan, without card details</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (SubscribeRequestBody request, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                BillingResults.Shopper(user) is not { } shopper
                    ? BillingResults.Refuse(401, "Sign in to subscribe.")
                    : await BillingResults.Run(() => billing.Subscribe(shopper, request.PlanHandle, ct), s => Results.Created($"api/subscriptions/{s.Id}", s)))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Shows one of the shopper's subscriptions, including whether anything is owed</summary>
public class SubscriptionGetEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                BillingResults.Shopper(user) is not { } shopper
                    ? BillingResults.Refuse(401, "Sign in to see a subscription.")
                    : await BillingResults.Run(() => billing.Get(shopper, subscriptionId, ct)))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Pauses a subscription</summary>
public class SubscriptionPauseEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                BillingResults.Shopper(user) is not { } shopper
                    ? BillingResults.Refuse(401, "Sign in first.")
                    : await BillingResults.Run(() => billing.Pause(shopper, subscriptionId, ct)))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Resumes a paused subscription</summary>
public class SubscriptionResumeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                BillingResults.Shopper(user) is not { } shopper
                    ? BillingResults.Refuse(401, "Sign in first.")
                    : await BillingResults.Run(() => billing.Resume(shopper, subscriptionId, ct)))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Cancels a subscription</summary>
public class SubscriptionCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                BillingResults.Shopper(user) is not { } shopper
                    ? BillingResults.Refuse(401, "Sign in first.")
                    : await BillingResults.Run(() => billing.Cancel(shopper, subscriptionId, ct)))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Restarts a cancelled subscription</summary>
public class SubscriptionRestartEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                BillingResults.Shopper(user) is not { } shopper
                    ? BillingResults.Refuse(401, "Sign in first.")
                    : await BillingResults.Run(() => billing.Restart(shopper, subscriptionId, ct)))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Switches a subscription (cancelled ones included) to another plan</summary>
public class SubscriptionSwitchEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, SwitchRequestBody request, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                BillingResults.Shopper(user) is not { } shopper
                    ? BillingResults.Refuse(401, "Sign in first.")
                    : await BillingResults.Run(() => billing.Switch(shopper, subscriptionId, request.PlanHandle, ct)))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Shows the metered usage on the single day the shopper picked</summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, string? date, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                BillingResults.Shopper(user) is not { } shopper
                    ? BillingResults.Refuse(401, "Sign in first.")
                    : await BillingResults.Run(() => billing.Usage(shopper, subscriptionId, date, ct)))
            .WithTags("BillingEndpoints");
    }
}

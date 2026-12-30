using System;
using System.Globalization;
using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public class SubscribeRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
}

public class SwitchPlanRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
}

/// <summary>
/// A signed-in shopper subscribes to a plan (no card details)
/// </summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (SubscribeRequest request, MaxioGateway billing, ClaimsPrincipal user, CancellationToken ct) =>
            {
                var (subscription, created) = await billing.SubscribeAsync(BillingUser.Name(user), request.PlanHandle, ct);
                return created
                    ? Results.Created($"api/subscriptions/{subscription.SubscriptionId}", subscription)
                    : Results.Ok(subscription);
            })
           .Produces<SubscriptionDto>()
           .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>
/// A shopper's subscription, with whether anything is still owed on it
/// </summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, MaxioGateway billing, ClaimsPrincipal user, CancellationToken ct) =>
                Results.Ok(await billing.GetSubscriptionAsync(BillingUser.Name(user), subscriptionId, ct)))
           .Produces<SubscriptionDto>()
           .WithTags("SubscriptionEndpoints");
    }
}

public class PauseSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, MaxioGateway billing, ClaimsPrincipal user, CancellationToken ct) =>
                Results.Ok(await billing.PauseAsync(BillingUser.Name(user), subscriptionId, ct)))
           .Produces<SubscriptionDto>()
           .WithTags("SubscriptionEndpoints");
    }
}

public class ResumeSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, MaxioGateway billing, ClaimsPrincipal user, CancellationToken ct) =>
                Results.Ok(await billing.ResumeAsync(BillingUser.Name(user), subscriptionId, ct)))
           .Produces<SubscriptionDto>()
           .WithTags("SubscriptionEndpoints");
    }
}

public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, MaxioGateway billing, ClaimsPrincipal user, CancellationToken ct) =>
                Results.Ok(await billing.CancelAsync(BillingUser.Name(user), subscriptionId, ct)))
           .Produces<SubscriptionDto>()
           .WithTags("SubscriptionEndpoints");
    }
}

public class RestartSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, MaxioGateway billing, ClaimsPrincipal user, CancellationToken ct) =>
                Results.Ok(await billing.RestartAsync(BillingUser.Name(user), subscriptionId, ct)))
           .Produces<SubscriptionDto>()
           .WithTags("SubscriptionEndpoints");
    }
}

public class SwitchSubscriptionPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, SwitchPlanRequest request, MaxioGateway billing, ClaimsPrincipal user, CancellationToken ct) =>
                Results.Ok(await billing.SwitchAsync(BillingUser.Name(user), subscriptionId, request.PlanHandle, ct)))
           .Produces<SubscriptionDto>()
           .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>
/// Metered usage of a subscription on one day
/// </summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, string? date, MaxioGateway billing, ClaimsPrincipal user, CancellationToken ct) =>
            {
                if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                    throw new BillingException(400, "date is required and must look like YYYY-MM-DD.");
                return Results.Ok(await billing.UsageAsync(BillingUser.Name(user), subscriptionId, day, ct));
            })
           .Produces<UsageResult>()
           .WithTags("SubscriptionEndpoints");
    }
}

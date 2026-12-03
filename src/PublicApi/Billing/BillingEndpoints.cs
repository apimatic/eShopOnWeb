using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Lists the plans a shopper can subscribe to
/// </summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (BillingService billing, CancellationToken ct) =>
            {
            var (plans, truncated) = await billing.ListPlansAsync(ct);
            var response = new ListPlansResponse(System.Guid.NewGuid()) { Truncated = truncated };
            response.Plans.AddRange(plans);
            return Results.Ok(response);
            })
            .WithTags("PlanEndpoints");
    }
}

/// <summary>
/// Subscribes the signed-in shopper to a plan
/// </summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, SubscribeRequest request, BillingService billing, CancellationToken ct) =>
            {
            var sub = await billing.SubscribeAsync(user, request.PlanHandle, ct);
            return Results.Created($"api/subscriptions/{sub.Id}", new SubscriptionViewResponse(request.CorrelationId(), sub));
            })
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>
/// Shows one of the shopper's subscriptions
/// </summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, int subscriptionId, BillingService billing, CancellationToken ct) =>
            {
            var sub = await billing.GetSubscriptionAsync(user, subscriptionId, ct);
            return Results.Ok(new SubscriptionViewResponse(System.Guid.NewGuid(), sub));
            })
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>
/// Pauses a subscription
/// </summary>
public class PauseSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/pause",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, int subscriptionId, BillingService billing, CancellationToken ct) =>
            {
            var sub = await billing.PauseAsync(user, subscriptionId, ct);
            return Results.Ok(new SubscriptionViewResponse(System.Guid.NewGuid(), sub));
            })
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>
/// Resumes a paused subscription
/// </summary>
public class ResumeSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/resume",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, int subscriptionId, BillingService billing, CancellationToken ct) =>
            {
            var sub = await billing.ResumeAsync(user, subscriptionId, ct);
            return Results.Ok(new SubscriptionViewResponse(System.Guid.NewGuid(), sub));
            })
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>
/// Cancels a subscription
/// </summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, int subscriptionId, BillingService billing, CancellationToken ct) =>
            {
            var sub = await billing.CancelAsync(user, subscriptionId, ct);
            return Results.Ok(new SubscriptionViewResponse(System.Guid.NewGuid(), sub));
            })
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>
/// Restarts a cancelled subscription
/// </summary>
public class RestartSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/restart",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, int subscriptionId, BillingService billing, CancellationToken ct) =>
            {
            var sub = await billing.RestartAsync(user, subscriptionId, ct);
            return Results.Ok(new SubscriptionViewResponse(System.Guid.NewGuid(), sub));
            })
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>
/// Switches a subscription to another plan
/// </summary>
public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, int subscriptionId, SwitchPlanRequest request, BillingService billing, CancellationToken ct) =>
            {
            var sub = await billing.SwitchPlanAsync(user, subscriptionId, request.PlanHandle, ct);
            return Results.Ok(new SubscriptionViewResponse(request.CorrelationId(), sub));
            })
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>
/// Shows the metered usage of a subscription on one day
/// </summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}/usage",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, int subscriptionId, string? date, BillingService billing, CancellationToken ct) =>
            {
            return Results.Ok(await billing.GetUsageAsync(user, subscriptionId, date, ct));
            })
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>
/// Staff: adds a plan
/// </summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreatePlanRequest request, BillingService billing, CancellationToken ct) =>
            {
            var plan = await billing.CreatePlanAsync(request, ct);
            return Results.Created($"api/plans", new PlanResponse(request.CorrelationId(), plan));
            })
            .WithTags("AdminBillingEndpoints");
    }
}

/// <summary>
/// Staff: prices a plan in another currency
/// </summary>
public class AddCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int planId, CurrencyPriceRequest request, BillingService billing, CancellationToken ct) =>
            {
            return Results.Ok(await billing.AddCurrencyPriceAsync(planId, request, ct));
            })
            .WithTags("AdminBillingEndpoints");
    }
}

/// <summary>
/// Staff: sets the date a subscriber is next billed
/// </summary>
public class SetNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, NextBillingDateRequest request, BillingService billing, CancellationToken ct) =>
            {
            return Results.Ok(await billing.SetNextBillingDateAsync(subscriptionId, request.Date, ct));
            })
            .WithTags("AdminBillingEndpoints");
    }
}

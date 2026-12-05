using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

internal static class CallerExtensions
{
    internal static string Caller(ClaimsPrincipal user) => user.Identity?.Name ?? throw new BillingException(401, "Caller identity is missing from the token.");
}

/// <summary>
/// Lists the plans a shopper can subscribe to
/// </summary>
public class PlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (MaxioBillingService svc, CancellationToken ct) =>
            {
                var result = await svc.ListPlans(ct);
                return Results.Ok(result);
            })
            .Produces<ListPlansResponse>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>
/// Subscribes the signed-in shopper to a plan (no card details)
/// </summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, PlanHandleRequest request, MaxioBillingService svc, CancellationToken ct) =>
            {
                var result = await svc.Subscribe(CallerExtensions.Caller(user), request.PlanHandle, ct);
                return Results.Created($"api/subscriptions/{result.Id}", result);
            })
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>
/// Shows one of the caller's subscriptions, including whether it is paid
/// </summary>
public class SubscriptionGetEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, int subscriptionId, MaxioBillingService svc, CancellationToken ct) =>
            {
                var result = await svc.GetSubscription(CallerExtensions.Caller(user), subscriptionId, ct);
                return Results.Ok(result);
            })
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>
/// Pauses one of the caller's subscriptions
/// </summary>
public class SubscriptionPauseEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/pause",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, int subscriptionId, MaxioBillingService svc, CancellationToken ct) =>
            {
                var result = await svc.Pause(CallerExtensions.Caller(user), subscriptionId, ct);
                return Results.Ok(result);
            })
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>
/// Resumes one of the caller's subscriptions
/// </summary>
public class SubscriptionResumeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/resume",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, int subscriptionId, MaxioBillingService svc, CancellationToken ct) =>
            {
                var result = await svc.Resume(CallerExtensions.Caller(user), subscriptionId, ct);
                return Results.Ok(result);
            })
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>
/// Cancels one of the caller's subscriptions
/// </summary>
public class SubscriptionCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, int subscriptionId, MaxioBillingService svc, CancellationToken ct) =>
            {
                var result = await svc.Cancel(CallerExtensions.Caller(user), subscriptionId, ct);
                return Results.Ok(result);
            })
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>
/// Restarts one of the caller's subscriptions
/// </summary>
public class SubscriptionRestartEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/restart",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, int subscriptionId, MaxioBillingService svc, CancellationToken ct) =>
            {
                var result = await svc.Restart(CallerExtensions.Caller(user), subscriptionId, ct);
                return Results.Ok(result);
            })
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>
/// Switches one of the caller's subscriptions to another plan
/// </summary>
public class SubscriptionSwitchEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, int subscriptionId, PlanHandleRequest request, MaxioBillingService svc, CancellationToken ct) =>
            {
                var result = await svc.Switch(CallerExtensions.Caller(user), subscriptionId, request.PlanHandle, ct);
                return Results.Ok(result);
            })
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>
/// Shows the caller's metered usage on a single day
/// </summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}/usage",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, int subscriptionId, string? date, MaxioBillingService svc, CancellationToken ct) =>
            {
                var result = await svc.Usage(CallerExtensions.Caller(user), subscriptionId, date, ct);
                return Results.Ok(result);
            })
            .Produces<UsageResponse>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>
/// Staff: adds a plan with name, monthly price and brand
/// </summary>
public class AdminPlanCreateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreatePlanRequest request, MaxioBillingService svc, CancellationToken ct) =>
            {
                var result = await svc.CreatePlan(request.Name, request.MonthlyPrice ?? request.Price, request.Brand, ct);
                return Results.Created($"api/plans/{result.Id}", result);
            })
            .Produces<PlanDto>(201)
            .WithTags("BillingEndpoints");
    }
}

/// <summary>
/// Staff: prices a plan in another currency
/// </summary>
public class AdminPlanCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int planId, CurrencyPriceRequest request, MaxioBillingService svc, CancellationToken ct) =>
            {
                var result = await svc.AddCurrencyPrice(planId, request.Currency, request.Price, ct);
                return Results.Ok(result);
            })
            .Produces<PlanCurrencyPricesResponse>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>
/// Staff: sets the date a subscriber is next billed
/// </summary>
public class AdminNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, NextBillingDateRequest request, MaxioBillingService svc, CancellationToken ct) =>
            {
                var result = await svc.SetNextBillingDate(subscriptionId, request.Date, ct);
                return Results.Ok(result);
            })
            .Produces<NextBillingDateResponse>()
            .WithTags("BillingEndpoints");
    }
}

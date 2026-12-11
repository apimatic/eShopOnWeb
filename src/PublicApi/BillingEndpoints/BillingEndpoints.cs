using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>Shared plumbing: the caller comes from the JWT, a request the app cannot carry out answers 4xx with a reason.</summary>
internal static class Billing
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    public static string? UserName(ClaimsPrincipal user) =>
        user.FindFirst(ClaimTypes.Name)?.Value ?? user.Identity?.Name;

    public static async Task<IResult> Run(ClaimsPrincipal user, ILogger logger, string operation, Func<string, Task<IResult>> action, bool needsUser = true)
    {
        var name = UserName(user);
        if (needsUser && string.IsNullOrWhiteSpace(name))
            return Error(401, "The token carries no user name.");
        try
        {
            return await action(name ?? string.Empty);
        }
        catch (BillingException ex)
        {
            if (ex.Status >= 500) logger.LogError(ex, "{Operation} failed for {User}: {Status}", operation, name, ex.Status);
            else logger.LogWarning("{Operation} refused for {User}: {Status} {Reason}", operation, name, ex.Status, ex.Message);
            return Error(ex.Status, ex.Message);
        }
    }

    public static IResult Error(int status, string message) =>
        Results.Json(new { statusCode = status, message }, statusCode: status);
}

/// <summary>List the plans a shopper can subscribe to</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = Billing.Scheme)] async
            (ClaimsPrincipal user, MaxioBillingService billing, ILogger<ListPlansEndpoint> logger, CancellationToken ct) =>
                await Billing.Run(user, logger, "ListPlans", async _ => Results.Ok(await billing.ListPlans(ct)), needsUser: false))
            .Produces<PlanListDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Subscribe the signed-in shopper to a plan (no card details)</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = Billing.Scheme)] async
            (SubscribeRequestBody request, ClaimsPrincipal user, MaxioBillingService billing, ILogger<SubscribeEndpoint> logger, CancellationToken ct) =>
                await Billing.Run(user, logger, "Subscribe", async u => Results.Ok(await billing.Subscribe(u, request.PlanHandle, ct))))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>One of the shopper's own subscriptions</summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}",
            [Authorize(AuthenticationSchemes = Billing.Scheme)] async
            (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, ILogger<GetSubscriptionEndpoint> logger, CancellationToken ct) =>
                await Billing.Run(user, logger, "GetSubscription", async u => Results.Ok(await billing.GetSubscription(u, subscriptionId, ct))))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Pause and resume a subscription</summary>
public class PauseResumeEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/pause",
            [Authorize(AuthenticationSchemes = Billing.Scheme)] async
            (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, ILogger<PauseResumeEndpoints> logger, CancellationToken ct) =>
                await Billing.Run(user, logger, "Pause", async u => Results.Ok(await billing.Pause(u, subscriptionId, ct))))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId}/resume",
            [Authorize(AuthenticationSchemes = Billing.Scheme)] async
            (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, ILogger<PauseResumeEndpoints> logger, CancellationToken ct) =>
                await Billing.Run(user, logger, "Resume", async u => Results.Ok(await billing.Resume(u, subscriptionId, ct))))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Cancel and restart a subscription</summary>
public class CancelRestartEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = Billing.Scheme)] async
            (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, ILogger<CancelRestartEndpoints> logger, CancellationToken ct) =>
                await Billing.Run(user, logger, "Cancel", async u => Results.Ok(await billing.Cancel(u, subscriptionId, ct))))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId}/restart",
            [Authorize(AuthenticationSchemes = Billing.Scheme)] async
            (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, ILogger<CancelRestartEndpoints> logger, CancellationToken ct) =>
                await Billing.Run(user, logger, "Restart", async u => Results.Ok(await billing.Restart(u, subscriptionId, ct))))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Switch a subscription to another plan</summary>
public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = Billing.Scheme)] async
            (int subscriptionId, SwitchRequestBody request, ClaimsPrincipal user, MaxioBillingService billing, ILogger<SwitchPlanEndpoint> logger, CancellationToken ct) =>
                await Billing.Run(user, logger, "Switch", async u => Results.Ok(await billing.Switch(u, subscriptionId, request.PlanHandle, ct))))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Metered usage on one day</summary>
public class UsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}/usage",
            [Authorize(AuthenticationSchemes = Billing.Scheme)] async
            (int subscriptionId, string? date, ClaimsPrincipal user, MaxioBillingService billing, ILogger<UsageEndpoint> logger, CancellationToken ct) =>
                await Billing.Run(user, logger, "Usage", async u => Results.Ok(await billing.Usage(u, subscriptionId, date, ct))))
            .Produces<UsageDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Staff: add a plan</summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = Billing.Admin, AuthenticationSchemes = Billing.Scheme)] async
            (CreatePlanRequestBody request, ClaimsPrincipal user, MaxioBillingService billing, ILogger<CreatePlanEndpoint> logger, CancellationToken ct) =>
                await Billing.Run(user, logger, "CreatePlan", async _ =>
                {
                    var plan = await billing.CreatePlan(request, ct);
                    return Results.Created($"api/plans#{plan.PlanId}", plan);
                }, needsUser: false))
            .Produces<PlanDto>(StatusCodes.Status201Created)
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Staff: price a plan in another currency</summary>
public class CurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = Billing.Admin, AuthenticationSchemes = Billing.Scheme)] async
            (int planId, CurrencyPriceRequestBody request, ClaimsPrincipal user, MaxioBillingService billing, ILogger<CurrencyPriceEndpoint> logger, CancellationToken ct) =>
                await Billing.Run(user, logger, "CurrencyPrice", async _ => Results.Ok(await billing.SetCurrencyPrice(planId, request, ct)), needsUser: false))
            .Produces<CurrencyPriceDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Staff: set the date a subscriber is next billed</summary>
public class NextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
            [Authorize(Roles = Billing.Admin, AuthenticationSchemes = Billing.Scheme)] async
            (int subscriptionId, NextBillingDateRequestBody request, ClaimsPrincipal user, MaxioBillingService billing, ILogger<NextBillingDateEndpoint> logger, CancellationToken ct) =>
                await Billing.Run(user, logger, "NextBillingDate", async _ => Results.Ok(await billing.SetNextBillingDate(subscriptionId, request.Date, ct)), needsUser: false))
            .Produces<NextBillingDateDto>()
            .WithTags("BillingEndpoints");
    }
}

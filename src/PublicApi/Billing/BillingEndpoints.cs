using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Billing;

// Request bodies
public record SubscribeRequest(string? PlanHandle);
public record SwitchPlanRequest(string? PlanHandle);
public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, string? Brand, string? Description);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? Date);
public record ListPlansResponse(System.Collections.Generic.IReadOnlyList<PlanDto> Plans, bool Truncated);

internal static class BillingAuth
{
    public const string SHOPPER_SCHEME = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>The caller's identity comes from the JWT (its name claim), never from the request.</summary>
    public static string UserName(ClaimsPrincipal user) =>
        user.Identity?.Name ?? user.FindFirstValue(ClaimTypes.Name)
        ?? throw new BillingException(401, "The token carries no user name.");
}

/// <summary>GET /api/plans</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
                [Authorize(AuthenticationSchemes = BillingAuth.SHOPPER_SCHEME)] async (PlanService plans, CancellationToken ct) =>
                {
                    var offered = await plans.ListOffered(ct);
                    return Results.Ok(new ListPlansResponse(offered.Plans, offered.Truncated));
                })
            .Produces<ListPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>POST /api/subscriptions</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
                [Authorize(AuthenticationSchemes = BillingAuth.SHOPPER_SCHEME)] async (SubscribeRequest request, ClaimsPrincipal user,
                    SubscriptionService subscriptions, CancellationToken ct) =>
                {
                    var created = await subscriptions.Subscribe(BillingAuth.UserName(user), request.PlanHandle, ct);
                    return Results.Created($"api/subscriptions/{created.Id}", created);
                })
            .Produces<SubscriptionDto>(StatusCodes.Status201Created)
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>GET /api/subscriptions/{subscriptionId}</summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}",
                [Authorize(AuthenticationSchemes = BillingAuth.SHOPPER_SCHEME)] async (int subscriptionId, ClaimsPrincipal user,
                    SubscriptionService subscriptions, CancellationToken ct) =>
                    Results.Ok(await subscriptions.Get(BillingAuth.UserName(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>POST /api/subscriptions/{subscriptionId}/pause and /resume</summary>
public class PauseResumeSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
                [Authorize(AuthenticationSchemes = BillingAuth.SHOPPER_SCHEME)] async (int subscriptionId, ClaimsPrincipal user,
                    SubscriptionService subscriptions, CancellationToken ct) =>
                    Results.Ok(await subscriptions.Pause(BillingAuth.UserName(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
                [Authorize(AuthenticationSchemes = BillingAuth.SHOPPER_SCHEME)] async (int subscriptionId, ClaimsPrincipal user,
                    SubscriptionService subscriptions, CancellationToken ct) =>
                    Results.Ok(await subscriptions.Resume(BillingAuth.UserName(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>POST /api/subscriptions/{subscriptionId}/cancel and /restart</summary>
public class CancelRestartSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
                [Authorize(AuthenticationSchemes = BillingAuth.SHOPPER_SCHEME)] async (int subscriptionId, ClaimsPrincipal user,
                    SubscriptionService subscriptions, CancellationToken ct) =>
                    Results.Ok(await subscriptions.Cancel(BillingAuth.UserName(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
                [Authorize(AuthenticationSchemes = BillingAuth.SHOPPER_SCHEME)] async (int subscriptionId, ClaimsPrincipal user,
                    SubscriptionService subscriptions, CancellationToken ct) =>
                    Results.Ok(await subscriptions.Restart(BillingAuth.UserName(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>POST /api/subscriptions/{subscriptionId}/switch</summary>
public class SwitchSubscriptionPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
                [Authorize(AuthenticationSchemes = BillingAuth.SHOPPER_SCHEME)] async (int subscriptionId, SwitchPlanRequest request,
                    ClaimsPrincipal user, SubscriptionService subscriptions, CancellationToken ct) =>
                    Results.Ok(await subscriptions.Switch(BillingAuth.UserName(user), subscriptionId, request.PlanHandle, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>GET /api/subscriptions/{subscriptionId}/usage?date=YYYY-MM-DD</summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
                [Authorize(AuthenticationSchemes = BillingAuth.SHOPPER_SCHEME)] async (int subscriptionId, string? date,
                    ClaimsPrincipal user, SubscriptionService subscriptions, CancellationToken ct) =>
                    Results.Ok(await subscriptions.UsageForDay(BillingAuth.UserName(user), subscriptionId, date, ct)))
            .Produces<UsageForDayDto>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>POST /api/admin/plans</summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
                [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                async (CreatePlanRequest request, PlanService plans, CancellationToken ct) =>
                {
                    var plan = await plans.Create(request.Name, request.MonthlyPrice, request.Brand, request.Description, ct);
                    return Results.Created($"api/plans", plan);
                })
            .Produces<PlanDto>(StatusCodes.Status201Created)
            .WithTags("AdminBillingEndpoints");
    }
}

/// <summary>POST /api/admin/plans/{planId}/currency-prices</summary>
public class CreateCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
                [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                async (int planId, CurrencyPriceRequest request, PlanService plans, CancellationToken ct) =>
                    Results.Ok(await plans.SetCurrencyPrice(planId, request.Currency, request.Price, ct)))
            .Produces<CurrencyPriceDto>()
            .WithTags("AdminBillingEndpoints");
    }
}

/// <summary>PUT /api/admin/subscriptions/{subscriptionId}/next-billing-date</summary>
public class SetNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
                [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                async (int subscriptionId, NextBillingDateRequest request, SubscriptionService subscriptions, CancellationToken ct) =>
                    Results.Ok(await subscriptions.SetNextBillingDate(subscriptionId, request.Date, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("AdminBillingEndpoints");
    }
}

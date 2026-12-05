using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record SubscribeRequest(string? PlanHandle);
public record SwitchPlanRequest(string? PlanHandle);
public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, string? Brand, int? BrandId);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? Date);

internal static class MaxioRoutes
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Staff = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    public static string? UserName(ClaimsPrincipal user) => user.Identity?.Name;
}

/// <summary>Lists the plans a shopper can subscribe to.</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = MaxioRoutes.Scheme)] async (MaxioBillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.ListPlansAsync(ct)))
            .Produces<PlanListDto>().WithTags("MaxioEndpoints");
}

/// <summary>Subscribes the signed-in shopper to a plan.</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = MaxioRoutes.Scheme)] async (SubscribeRequest request, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
            {
                var sub = await billing.SubscribeAsync(MaxioRoutes.UserName(user), request.PlanHandle, ct);
                return Results.Created($"api/subscriptions/{sub.SubscriptionId}", sub);
            })
            .Produces<SubscriptionDto>(StatusCodes.Status201Created).WithTags("MaxioEndpoints");
}

/// <summary>Shows one of the shopper's subscriptions.</summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = MaxioRoutes.Scheme)] async (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.GetSubscriptionAsync(MaxioRoutes.UserName(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("MaxioEndpoints");
}

public class PauseSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = MaxioRoutes.Scheme)] async (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.PauseAsync(MaxioRoutes.UserName(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("MaxioEndpoints");
}

public class ResumeSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = MaxioRoutes.Scheme)] async (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.ResumeAsync(MaxioRoutes.UserName(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("MaxioEndpoints");
}

public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = MaxioRoutes.Scheme)] async (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.CancelAsync(MaxioRoutes.UserName(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("MaxioEndpoints");
}

public class RestartSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = MaxioRoutes.Scheme)] async (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.RestartAsync(MaxioRoutes.UserName(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("MaxioEndpoints");
}

public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = MaxioRoutes.Scheme)] async (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.SwitchAsync(MaxioRoutes.UserName(user), subscriptionId, request.PlanHandle, ct)))
            .Produces<SubscriptionDto>().WithTags("MaxioEndpoints");
}

public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = MaxioRoutes.Scheme)] async (int subscriptionId, string? date, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.GetUsageAsync(MaxioRoutes.UserName(user), subscriptionId, date, ct)))
            .Produces<UsageDto>().WithTags("MaxioEndpoints");
}

/// <summary>Staff: add a plan (a Maxio product in the product family of its catalog brand).</summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/admin/plans",
            [Authorize(Roles = MaxioRoutes.Staff, AuthenticationSchemes = MaxioRoutes.Scheme)] async (CreatePlanRequest request, MaxioBillingService billing, CancellationToken ct) =>
            {
                var plan = await billing.CreatePlanAsync(request.Name, request.MonthlyPrice, request.Brand, request.BrandId, ct);
                return Results.Created($"api/plans/{plan.PlanId}", plan);
            })
            .Produces<PlanDto>(StatusCodes.Status201Created).WithTags("MaxioEndpoints");
}

/// <summary>Staff: price a plan in another currency.</summary>
public class SetCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = MaxioRoutes.Staff, AuthenticationSchemes = MaxioRoutes.Scheme)] async (int planId, CurrencyPriceRequest request, MaxioBillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.SetCurrencyPriceAsync(planId, request.Currency, request.Price, ct)))
            .Produces<CurrencyPriceDto>().WithTags("MaxioEndpoints");
}

/// <summary>Staff: set the date a subscriber is next billed.</summary>
public class SetNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = MaxioRoutes.Staff, AuthenticationSchemes = MaxioRoutes.Scheme)] async (int subscriptionId, NextBillingDateRequest request, MaxioBillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.SetNextBillingDateAsync(subscriptionId, request.Date, ct)))
            .Produces<SubscriptionDto>().WithTags("MaxioEndpoints");
}

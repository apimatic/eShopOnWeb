using System;
using System.Globalization;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public record SubscribeRequest(string? PlanHandle);
public record SwitchPlanRequest(string? PlanHandle);
public record CreatePlanRequest(string? Name, decimal? Price, int? BrandId, string? Brand, string? Description);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? Date);

internal static class Caller
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Tag = "BillingEndpoints";

    /// <summary>The caller's identity comes from the JWT; a token without a name is refused.</summary>
    public static string Name(ClaimsPrincipal user) =>
        user.Identity?.Name is { Length: > 0 } n ? n : throw new MaxioFailure(401, "The token carries no user name.");

    public static DateOnly ParseDate(string? value, string what)
    {
        if (!DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            throw MaxioFailure.BadRequest($"{what} must be a date in the form YYYY-MM-DD.");
        return d;
    }
}

/// <summary>Lists the plans a shopper can subscribe to.</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = Caller.Scheme)] async (BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.ListPlans(ct)))
           .Produces<PlanListDto>().WithTags(Caller.Tag);
}

/// <summary>A signed-in shopper subscribes to a plan, without card details.</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = Caller.Scheme)] async (ClaimsPrincipal user, SubscribeRequest request, BillingService billing, CancellationToken ct) =>
            {
                var s = await billing.Subscribe(Caller.Name(user), request?.PlanHandle, ct);
                return Results.Created($"api/subscriptions/{s.SubscriptionId}", s);
            })
           .Produces<SubscriptionDto>(StatusCodes.Status201Created).WithTags(Caller.Tag);
}

/// <summary>One of the caller's subscriptions, with <c>paid</c>.</summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = Caller.Scheme)] async (ClaimsPrincipal user, int subscriptionId, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.GetSubscription(Caller.Name(user), subscriptionId, ct)))
           .Produces<SubscriptionDto>().WithTags(Caller.Tag);
}

public class PauseSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = Caller.Scheme)] async (ClaimsPrincipal user, int subscriptionId, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.Pause(Caller.Name(user), subscriptionId, ct)))
           .Produces<SubscriptionDto>().WithTags(Caller.Tag);
}

public class ResumeSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = Caller.Scheme)] async (ClaimsPrincipal user, int subscriptionId, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.Resume(Caller.Name(user), subscriptionId, ct)))
           .Produces<SubscriptionDto>().WithTags(Caller.Tag);
}

public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = Caller.Scheme)] async (ClaimsPrincipal user, int subscriptionId, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.Cancel(Caller.Name(user), subscriptionId, ct)))
           .Produces<SubscriptionDto>().WithTags(Caller.Tag);
}

public class RestartSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = Caller.Scheme)] async (ClaimsPrincipal user, int subscriptionId, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.Restart(Caller.Name(user), subscriptionId, ct)))
           .Produces<SubscriptionDto>().WithTags(Caller.Tag);
}

public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = Caller.Scheme)] async (ClaimsPrincipal user, int subscriptionId, SwitchPlanRequest request, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.Switch(Caller.Name(user), subscriptionId, request?.PlanHandle, ct)))
           .Produces<SubscriptionDto>().WithTags(Caller.Tag);
}

public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = Caller.Scheme)] async (ClaimsPrincipal user, int subscriptionId, string? date, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.GetUsage(Caller.Name(user), subscriptionId, Caller.ParseDate(date, "date"), ct)))
           .Produces<UsageDto>().WithTags(Caller.Tag);
}

/// <summary>Staff add a plan: name, monthly price and one of the catalog's brands.</summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (CreatePlanRequest request, BillingService billing, CancellationToken ct) =>
            {
                if (request?.Price is null) throw MaxioFailure.BadRequest("A monthly price is required.");
                var plan = await billing.CreatePlan(request.Name, request.Price.Value, request.BrandId, request.Brand, request.Description, ct);
                return Results.Created("api/plans", plan);
            })
           .Produces<PlanDto>(StatusCodes.Status201Created).WithTags(Caller.Tag);
}

public class AddCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (int planId, CurrencyPriceRequest request, BillingService billing, CancellationToken ct) =>
            {
                if (request?.Price is null) throw MaxioFailure.BadRequest("A price is required.");
                var r = await billing.AddCurrencyPrice(planId, request.Currency, request.Price.Value, ct);
                return Results.Created($"api/admin/plans/{planId}/currency-prices", r);
            })
           .Produces(StatusCodes.Status201Created).WithTags(Caller.Tag);
}

public class SetNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (int subscriptionId, NextBillingDateRequest request, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.SetNextBillingDate(subscriptionId, Caller.ParseDate(request?.Date, "date"), ct)))
           .Produces<SubscriptionDto>().WithTags(Caller.Tag);
}

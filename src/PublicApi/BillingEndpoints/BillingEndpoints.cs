using System.Collections.Generic;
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

// Shoppers: any signed-in user (JWT); identity always comes from the token, never from the request.
// Staff: the Administrators role, as in CreateCatalogItemEndpoint.

/// <summary>Lists the plans a shopper can subscribe to.</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/plans",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                async (BillingService s, CancellationToken ct) => await HandleAsync(s, ct))
            .Produces<List<PlanDto>>().WithTags("BillingEndpoints");

    public async Task<IResult> HandleAsync(BillingService s, CancellationToken ct) => Results.Ok(await s.ListPlans(ct));
}

/// <summary>Subscribes the caller to a plan.</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                async (SubscribeRequest r, ClaimsPrincipal u, BillingService s, CancellationToken ct) => await HandleAsync(r, u, s, ct))
            .Produces<SubscriptionDto>(201).WithTags("BillingEndpoints");

    public async Task<IResult> HandleAsync(SubscribeRequest r, ClaimsPrincipal u, BillingService s, CancellationToken ct)
    {
        var sub = await s.Subscribe(u, r.PlanHandle, ct);
        return Results.Created($"api/subscriptions/{sub.Id}", sub);
    }
}

/// <summary>Shows one of the caller's subscriptions.</summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscriptions/{subscriptionId:int}",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                async (int subscriptionId, ClaimsPrincipal u, BillingService s, CancellationToken ct) => await HandleAsync(subscriptionId, u, s, ct))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

    public async Task<IResult> HandleAsync(int id, ClaimsPrincipal u, BillingService s, CancellationToken ct) =>
        Results.Ok(await s.Get(u, id, ct));
}

/// <summary>Pauses a subscription.</summary>
public class PauseSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                async (int subscriptionId, ClaimsPrincipal u, BillingService s, CancellationToken ct) => await HandleAsync(subscriptionId, u, s, ct))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

    public async Task<IResult> HandleAsync(int id, ClaimsPrincipal u, BillingService s, CancellationToken ct) =>
        Results.Ok(await s.Pause(u, id, ct));
}

/// <summary>Resumes a paused subscription.</summary>
public class ResumeSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                async (int subscriptionId, ClaimsPrincipal u, BillingService s, CancellationToken ct) => await HandleAsync(subscriptionId, u, s, ct))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

    public async Task<IResult> HandleAsync(int id, ClaimsPrincipal u, BillingService s, CancellationToken ct) =>
        Results.Ok(await s.Resume(u, id, ct));
}

/// <summary>Cancels a subscription.</summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                async (int subscriptionId, ClaimsPrincipal u, BillingService s, CancellationToken ct) => await HandleAsync(subscriptionId, u, s, ct))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

    public async Task<IResult> HandleAsync(int id, ClaimsPrincipal u, BillingService s, CancellationToken ct) =>
        Results.Ok(await s.Cancel(u, id, ct));
}

/// <summary>Restarts a canceled subscription.</summary>
public class RestartSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                async (int subscriptionId, ClaimsPrincipal u, BillingService s, CancellationToken ct) => await HandleAsync(subscriptionId, u, s, ct))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

    public async Task<IResult> HandleAsync(int id, ClaimsPrincipal u, BillingService s, CancellationToken ct) =>
        Results.Ok(await s.Restart(u, id, ct));
}

/// <summary>Switches a subscription to another plan.</summary>
public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                async (int subscriptionId, SwitchRequest r, ClaimsPrincipal u, BillingService s, CancellationToken ct) => await HandleAsync(subscriptionId, r, u, s, ct))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

    public async Task<IResult> HandleAsync(int id, SwitchRequest r, ClaimsPrincipal u, BillingService s, CancellationToken ct) =>
        Results.Ok(await s.Switch(u, id, r.PlanHandle, ct));
}

/// <summary>Metered usage of a subscription on one day.</summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                async (int subscriptionId, string? date, ClaimsPrincipal u, BillingService s, CancellationToken ct) => await HandleAsync(subscriptionId, date, u, s, ct))
            .Produces<DayUsageDto>().WithTags("BillingEndpoints");

    public async Task<IResult> HandleAsync(int id, string? date, ClaimsPrincipal u, BillingService s, CancellationToken ct) =>
        Results.Ok(await s.Usage(u, id, date, ct));
}

/// <summary>Staff: adds a plan.</summary>
public class AddPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/admin/plans",
                [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                async (AddPlanRequest r, BillingService s, CancellationToken ct) => await HandleAsync(r, s, ct))
            .Produces<PlanDto>(201).WithTags("BillingEndpoints");

    public async Task<IResult> HandleAsync(AddPlanRequest r, BillingService s, CancellationToken ct)
    {
        var plan = await s.AddPlan(r, ct);
        return Results.Created("api/plans", plan);
    }
}

/// <summary>Staff: prices a plan in another currency.</summary>
public class AddCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
                [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                async (int planId, CurrencyPriceRequest r, BillingService s, CancellationToken ct) => await HandleAsync(planId, r, s, ct))
            .Produces<CurrencyPriceDto>().WithTags("BillingEndpoints");

    public async Task<IResult> HandleAsync(int planId, CurrencyPriceRequest r, BillingService s, CancellationToken ct) =>
        Results.Ok(await s.SetCurrencyPrice(planId, r, ct));
}

/// <summary>Staff: sets the next billing date of a subscription.</summary>
public class SetNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
                [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                async (int subscriptionId, NextBillingDateRequest r, BillingService s, CancellationToken ct) => await HandleAsync(subscriptionId, r, s, ct))
            .Produces<NextBillingDateDto>().WithTags("BillingEndpoints");

    public async Task<IResult> HandleAsync(int id, NextBillingDateRequest r, BillingService s, CancellationToken ct) =>
        Results.Ok(await s.SetNextBillingDate(id, r.Date, ct));
}

using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public record SubscribeRequest(string? PlanHandle);
public record SwitchPlanRequest(string? PlanHandle);
public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, string? Brand);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? Date);

internal static class BillingAuth
{
    public const string SHOPPER = JwtBearerDefaults.AuthenticationScheme;
}

/// <summary>Lists the plans a shopper can subscribe to.</summary>
public class PlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = BillingAuth.SHOPPER)] async (BillingService billing, CancellationToken ct) => await HandleAsync(billing, ct))
            .Produces<PlanListDto>().WithTags("BillingEndpoints");
    }

    public async Task<IResult> HandleAsync(BillingService billing, CancellationToken ct) =>
        Results.Ok(await billing.ListPlans(ct));
}

/// <summary>Subscribes the signed-in shopper to a plan (no card details).</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = BillingAuth.SHOPPER)] async (ClaimsPrincipal user, SubscribeRequest request, BillingService billing, CancellationToken ct) =>
                await HandleAsync(user, request, billing, ct))
            .Produces<SubscriptionDto>(StatusCodes.Status201Created).WithTags("BillingEndpoints");
    }

    public async Task<IResult> HandleAsync(ClaimsPrincipal user, SubscribeRequest request, BillingService billing, CancellationToken ct)
    {
        var dto = await billing.Subscribe(user.Identity?.Name, request.PlanHandle, ct);
        return Results.Created($"api/subscriptions/{dto.Id}", dto);
    }
}

/// <summary>Shows one of the shopper's subscriptions.</summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = BillingAuth.SHOPPER)] async (ClaimsPrincipal user, int subscriptionId, BillingService billing, CancellationToken ct) =>
                await HandleAsync(user, subscriptionId, billing, ct))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }

    public async Task<IResult> HandleAsync(ClaimsPrincipal user, int id, BillingService billing, CancellationToken ct) =>
        Results.Ok(await billing.GetSubscription(user.Identity?.Name, id, ct));
}

public class PauseSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = BillingAuth.SHOPPER)] async (ClaimsPrincipal user, int subscriptionId, BillingService billing, CancellationToken ct) =>
                await HandleAsync(user, subscriptionId, billing, ct))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }

    public async Task<IResult> HandleAsync(ClaimsPrincipal user, int id, BillingService billing, CancellationToken ct) =>
        Results.Ok(await billing.Pause(user.Identity?.Name, id, ct));
}

public class ResumeSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = BillingAuth.SHOPPER)] async (ClaimsPrincipal user, int subscriptionId, BillingService billing, CancellationToken ct) =>
                await HandleAsync(user, subscriptionId, billing, ct))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }

    public async Task<IResult> HandleAsync(ClaimsPrincipal user, int id, BillingService billing, CancellationToken ct) =>
        Results.Ok(await billing.Resume(user.Identity?.Name, id, ct));
}

public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = BillingAuth.SHOPPER)] async (ClaimsPrincipal user, int subscriptionId, BillingService billing, CancellationToken ct) =>
                await HandleAsync(user, subscriptionId, billing, ct))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }

    public async Task<IResult> HandleAsync(ClaimsPrincipal user, int id, BillingService billing, CancellationToken ct) =>
        Results.Ok(await billing.Cancel(user.Identity?.Name, id, ct));
}

public class RestartSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = BillingAuth.SHOPPER)] async (ClaimsPrincipal user, int subscriptionId, BillingService billing, CancellationToken ct) =>
                await HandleAsync(user, subscriptionId, billing, ct))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }

    public async Task<IResult> HandleAsync(ClaimsPrincipal user, int id, BillingService billing, CancellationToken ct) =>
        Results.Ok(await billing.Restart(user.Identity?.Name, id, ct));
}

public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = BillingAuth.SHOPPER)] async (ClaimsPrincipal user, int subscriptionId, SwitchPlanRequest request, BillingService billing, CancellationToken ct) =>
                await HandleAsync(user, subscriptionId, request, billing, ct))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }

    public async Task<IResult> HandleAsync(ClaimsPrincipal user, int id, SwitchPlanRequest request, BillingService billing, CancellationToken ct) =>
        Results.Ok(await billing.Switch(user.Identity?.Name, id, request.PlanHandle, ct));
}

public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = BillingAuth.SHOPPER)] async (ClaimsPrincipal user, int subscriptionId, string? date, BillingService billing, CancellationToken ct) =>
                await HandleAsync(user, subscriptionId, date, billing, ct))
            .Produces<UsageDayDto>().WithTags("BillingEndpoints");
    }

    public async Task<IResult> HandleAsync(ClaimsPrincipal user, int id, string? date, BillingService billing, CancellationToken ct) =>
        Results.Ok(await billing.UsageForDay(user.Identity?.Name, id, date, ct));
}

/// <summary>Staff: adds a plan with name, monthly price and catalog brand.</summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (CreatePlanRequest request, BillingService billing, CancellationToken ct) =>
                await HandleAsync(request, billing, ct))
            .WithTags("BillingEndpoints");
    }

    public async Task<IResult> HandleAsync(CreatePlanRequest request, BillingService billing, CancellationToken ct) =>
        Results.Created("api/plans", await billing.CreatePlan(request.Name, request.MonthlyPrice, request.Brand, ct));
}

/// <summary>Staff: prices a plan in another currency.</summary>
public class CurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int planId, CurrencyPriceRequest request, BillingService billing, CancellationToken ct) =>
                await HandleAsync(planId, request, billing, ct))
            .WithTags("BillingEndpoints");
    }

    public async Task<IResult> HandleAsync(int planId, CurrencyPriceRequest request, BillingService billing, CancellationToken ct) =>
        Results.Ok(await billing.AddCurrencyPrice(planId, request.Currency, request.Price, ct));
}

/// <summary>Staff: sets the date a subscriber is next billed.</summary>
public class NextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, NextBillingDateRequest request, BillingService billing, CancellationToken ct) =>
                await HandleAsync(subscriptionId, request, billing, ct))
            .WithTags("BillingEndpoints");
    }

    public async Task<IResult> HandleAsync(int id, NextBillingDateRequest request, BillingService billing, CancellationToken ct) =>
        Results.Ok(await billing.SetNextBillingDate(id, request.Date, ct));
}

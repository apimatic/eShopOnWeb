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
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record SubscribeRequest(string? PlanHandle);
public record SwitchPlanRequest(string? PlanHandle);
public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, string? Brand);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? Date);

internal static class BillingEndpointHelpers
{
    public const string Bearer = JwtBearerDefaults.AuthenticationScheme;
    public const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    /// <summary>The caller's identity comes from the JWT (the name claim), never from the request.</summary>
    public static string Caller(ClaimsPrincipal principal) =>
        principal.FindFirstValue(ClaimTypes.Name) ?? principal.Identity?.Name
        ?? throw new BillingException(401, "The token carries no user name.");

    public static Task<IResult> Ok<T>(CancellationToken requestAborted, Func<CancellationToken, Task<T>> work) =>
        Respond(requestAborted, async t => Results.Ok(await work(t)));

    public static async Task<IResult> Respond(CancellationToken requestAborted, Func<CancellationToken, Task<IResult>> work)
    {
        try
        {
            return await MaxioBillingService.Bounded(requestAborted, work);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new BillingException(504, "Billing did not answer within the time allowed.");
        }
    }
}

/// <summary>List the plans a shopper can subscribe to</summary>
public class PlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = BillingEndpointHelpers.Bearer)] (MaxioBillingService billing, CancellationToken ct) =>
                BillingEndpointHelpers.Ok(ct, t => billing.ListPlansAsync(t)))
            .Produces<PlanList>().WithTags("BillingEndpoints");
    }
}

/// <summary>Subscribe the signed-in shopper to a plan</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = BillingEndpointHelpers.Bearer)] (SubscribeRequest request, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                BillingEndpointHelpers.Respond(ct, async t =>
                {
                    var dto = await billing.SubscribeAsync(BillingEndpointHelpers.Caller(user), request.PlanHandle ?? "", t);
                    return Results.Created($"api/subscriptions/{dto.SubscriptionId}", dto);
                }))
            .Produces<SubscriptionDto>(201).WithTags("BillingEndpoints");
    }
}

/// <summary>A shopper's subscription page</summary>
public class SubscriptionGetEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = BillingEndpointHelpers.Bearer)] (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                BillingEndpointHelpers.Ok(ct, t => billing.GetSubscriptionAsync(BillingEndpointHelpers.Caller(user), subscriptionId, t)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

/// <summary>Pause, resume, cancel, restart and switch a subscription</summary>
public class SubscriptionActionEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        const string bearer = BillingEndpointHelpers.Bearer;

        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = bearer)] (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                BillingEndpointHelpers.Ok(ct, t => billing.PauseAsync(BillingEndpointHelpers.Caller(user), subscriptionId, t)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = bearer)] (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                BillingEndpointHelpers.Ok(ct, t => billing.ResumeAsync(BillingEndpointHelpers.Caller(user), subscriptionId, t)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = bearer)] (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                BillingEndpointHelpers.Ok(ct, t => billing.CancelAsync(BillingEndpointHelpers.Caller(user), subscriptionId, t)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = bearer)] (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                BillingEndpointHelpers.Ok(ct, t => billing.RestartAsync(BillingEndpointHelpers.Caller(user), subscriptionId, t)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = bearer)] (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                BillingEndpointHelpers.Ok(ct, t => billing.SwitchAsync(BillingEndpointHelpers.Caller(user), subscriptionId, request.PlanHandle ?? "", t)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

/// <summary>Metered usage on one day</summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = BillingEndpointHelpers.Bearer)] (int subscriptionId, string? date, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
            {
                if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                    throw new BillingException(400, "date is required, as YYYY-MM-DD.");
                return BillingEndpointHelpers.Ok(ct, t => billing.GetUsageAsync(BillingEndpointHelpers.Caller(user), subscriptionId, day, t));
            })
            .Produces<UsageDto>().WithTags("BillingEndpoints");
    }
}

/// <summary>Staff: add a plan</summary>
public class AdminCreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BillingEndpointHelpers.Admins, AuthenticationSchemes = BillingEndpointHelpers.Bearer)] (CreatePlanRequest request, MaxioBillingService billing, CancellationToken ct) =>
                BillingEndpointHelpers.Respond(ct, async t =>
                {
                    if (request.MonthlyPrice is null) throw new BillingException(400, "monthlyPrice is required.");
                    var plan = await billing.CreatePlanAsync(request.Name ?? "", request.MonthlyPrice.Value, request.Brand ?? "", t);
                    return Results.Created($"api/admin/plans/{plan.PlanId}", plan);
                }))
            .Produces<PlanDto>(201).WithTags("BillingEndpoints");
    }
}

/// <summary>Staff: price a plan in another currency</summary>
public class AdminCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = BillingEndpointHelpers.Admins, AuthenticationSchemes = BillingEndpointHelpers.Bearer)] (int planId, CurrencyPriceRequest request, MaxioBillingService billing, CancellationToken ct) =>
                BillingEndpointHelpers.Respond(ct, async t =>
                {
                    if (request.Price is null) throw new BillingException(400, "price is required.");
                    return Results.Ok(await billing.SetCurrencyPriceAsync(planId, request.Currency ?? "", request.Price.Value, t));
                }))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Staff: set the date a subscriber is next billed</summary>
public class AdminNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = BillingEndpointHelpers.Admins, AuthenticationSchemes = BillingEndpointHelpers.Bearer)] (int subscriptionId, NextBillingDateRequest request, MaxioBillingService billing, CancellationToken ct) =>
            {
                if (!DateOnly.TryParseExact(request.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                    throw new BillingException(400, "date is required, as YYYY-MM-DD.");
                return BillingEndpointHelpers.Ok(ct, t => billing.SetNextBillingDateAsync(subscriptionId, day, t));
            })
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

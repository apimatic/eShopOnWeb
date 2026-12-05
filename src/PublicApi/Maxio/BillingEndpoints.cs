using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using BlazorShared.Models;
using CatalogBrand = Microsoft.eShopWeb.ApplicationCore.Entities.CatalogBrand;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public class ListPlansResponse : BaseResponse
{
    public ListPlansResponse(Guid correlationId) : base(correlationId) { }
    public List<PlanDto> Plans { get; set; } = new();
    /// <summary>True when the plan list was cut at the page cap.</summary>
    public bool Truncated { get; set; }
}

public class SubscriptionView : BaseResponse
{
    public SubscriptionView(Guid correlationId) : base(correlationId) { }
    public int SubscriptionId { get; set; }
    public string? State { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    /// <summary>True when nothing is owed on the subscription.</summary>
    public bool Paid { get; set; }
    public long BalanceInCents { get; set; }
    public DateTimeOffset? NextBillingAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
    public string? Currency { get; set; }

    public static SubscriptionView From(SubscriptionDto d) => new(Guid.NewGuid())
    {
        SubscriptionId = d.Id, State = d.State, PlanHandle = d.PlanHandle, PlanName = d.PlanName, Paid = d.Paid,
        BalanceInCents = d.BalanceInCents, NextBillingAt = d.NextBillingAt, CanceledAt = d.CanceledAt, Currency = d.Currency,
    };
}

public class UsageForDayResponse : BaseResponse
{
    public UsageForDayResponse(Guid correlationId) : base(correlationId) { }
    public DateOnly Date { get; set; }
    public List<ComponentUsage> Components { get; set; } = new();
    /// <summary>True when a component's usage was cut at the page cap.</summary>
    public bool Truncated { get; set; }
}

public record SubscribeRequestBody(string? PlanHandle);
public record SwitchRequestBody(string? PlanHandle);
public record CreatePlanRequestBody(string? Name, decimal? MonthlyPrice, string? Brand);
public record CurrencyPriceRequestBody(string? Currency, decimal? Price);
public record NextBillingDateRequestBody(DateOnly? Date);

internal static class BillingHttp
{

    public static string Identity(ClaimsPrincipal user) =>
        user.Identity?.Name ?? user.FindFirst(ClaimTypes.Name)?.Value
        ?? throw new BillingException(401, "The token carries no identity.");

    /// <summary>One boundary: the total budget for a call, and every refusal answered as a 4xx/5xx with a reason.</summary>
    public static async Task<IResult> Run(ILogger log, CancellationToken requestAborted, Func<CancellationToken, Task<IResult>> action)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(MaxioBilling.Budget);
        try
        {
            return await action(cts.Token);
        }
        catch (BillingException ex)
        {
            if (ex.Status >= 500) log.LogWarning("Billing request failed: {Status} {Message}", ex.Status, ex.Message);
            return Results.Json(new ErrorDetails { StatusCode = ex.Status, Message = ex.Message }, statusCode: ex.Status);
        }
        catch (OutcomeUnknownException)
        {
            return Results.Json(new ErrorDetails { StatusCode = 504, Message = "The outcome of the request is unknown; check before retrying." }, statusCode: 504);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            return Results.Json(new ErrorDetails { StatusCode = 504, Message = "The request ran out of time." }, statusCode: 504);
        }
    }

}

/// <summary>GET /api/plans</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (MaxioBilling billing, ILogger<ListPlansEndpoint> log, CancellationToken ct) =>
                BillingHttp.Run(log, ct, async t =>
                {
                    var (plans, truncated) = await billing.ListPlansAsync(t);
                    return Results.Ok(new ListPlansResponse(Guid.NewGuid()) { Plans = plans, Truncated = truncated });
                }))
            .Produces<ListPlansResponse>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>/api/subscriptions: subscribe, read, pause, resume, cancel, restart, switch, usage (shopper)</summary>
public class SubscriptionEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        const string scheme = JwtBearerDefaults.AuthenticationScheme;

        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = scheme)] (SubscribeRequestBody body, ClaimsPrincipal user, MaxioBilling billing, ILogger<SubscriptionEndpoints> log, CancellationToken ct) =>
                BillingHttp.Run(log, ct, async t =>
                {
                    var dto = await billing.SubscribeAsync(BillingHttp.Identity(user), body.PlanHandle, t);
                    return Results.Created($"api/subscriptions/{dto.Id}", SubscriptionView.From(dto));
                }))
            .Produces<SubscriptionView>(StatusCodes.Status201Created).WithTags("BillingEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = scheme)] (int subscriptionId, ClaimsPrincipal user, MaxioBilling billing, ILogger<SubscriptionEndpoints> log, CancellationToken ct) =>
                BillingHttp.Run(log, ct, async t =>
                    Results.Ok(SubscriptionView.From(await billing.GetSubscriptionAsync(BillingHttp.Identity(user), subscriptionId, t)))))
            .Produces<SubscriptionView>().WithTags("BillingEndpoints");

        Map(app, "pause", (b, u, id, t) => b.PauseAsync(u, id, t));
        Map(app, "resume", (b, u, id, t) => b.ResumeAsync(u, id, t));
        Map(app, "cancel", (b, u, id, t) => b.CancelAsync(u, id, t));
        Map(app, "restart", (b, u, id, t) => b.RestartAsync(u, id, t));

        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = scheme)] (int subscriptionId, SwitchRequestBody body, ClaimsPrincipal user, MaxioBilling billing, ILogger<SubscriptionEndpoints> log, CancellationToken ct) =>
                BillingHttp.Run(log, ct, async t =>
                    Results.Ok(SubscriptionView.From(await billing.SwitchAsync(BillingHttp.Identity(user), subscriptionId, body.PlanHandle, t)))))
            .Produces<SubscriptionView>().WithTags("BillingEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = scheme)] (int subscriptionId, string? date, ClaimsPrincipal user, MaxioBilling billing, ILogger<SubscriptionEndpoints> log, CancellationToken ct) =>
                BillingHttp.Run(log, ct, async t =>
                {
                    if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var day))
                        throw new BillingException(400, "The date query parameter must be a real date as YYYY-MM-DD.");
                    var (components, truncated) = await billing.UsageForDayAsync(BillingHttp.Identity(user), subscriptionId, day, t);
                    return Results.Ok(new UsageForDayResponse(Guid.NewGuid()) { Date = day, Components = components, Truncated = truncated });
                }))
            .Produces<UsageForDayResponse>().WithTags("BillingEndpoints");
    }

    private static void Map(IEndpointRouteBuilder app, string action, Func<MaxioBilling, string, int, CancellationToken, Task<SubscriptionDto>> run)
    {
        app.MapPost($"api/subscriptions/{{subscriptionId:int}}/{action}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (int subscriptionId, ClaimsPrincipal user, MaxioBilling billing, ILogger<SubscriptionEndpoints> log, CancellationToken ct) =>
                BillingHttp.Run(log, ct, async t =>
                    Results.Ok(SubscriptionView.From(await run(billing, BillingHttp.Identity(user), subscriptionId, t)))))
            .Produces<SubscriptionView>().WithTags("BillingEndpoints");
    }
}

/// <summary>/api/admin/...: plans, currency prices, next billing date (administrators)</summary>
public class AdminBillingEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        const string admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
        const string scheme = JwtBearerDefaults.AuthenticationScheme;

        app.MapPost("api/admin/plans",
            [Authorize(Roles = admin, AuthenticationSchemes = scheme)] (CreatePlanRequestBody body, IReadRepository<CatalogBrand> brands, MaxioBilling billing, ILogger<AdminBillingEndpoints> log, CancellationToken ct) =>
                BillingHttp.Run(log, ct, async t =>
                {
                    var plan = await billing.CreatePlanAsync((await brands.ListAsync(t)).AsReadOnly(), body.Name, body.MonthlyPrice, body.Brand, t);
                    return Results.Created($"api/admin/plans/{plan.Id}", plan);
                }))
            .Produces<PlanDto>(StatusCodes.Status201Created).WithTags("BillingEndpoints");

        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = admin, AuthenticationSchemes = scheme)] (int planId, CurrencyPriceRequestBody body, MaxioBilling billing, ILogger<AdminBillingEndpoints> log, CancellationToken ct) =>
                BillingHttp.Run(log, ct, async t => Results.Ok(await billing.SetCurrencyPriceAsync(planId, body.Currency, body.Price, t))))
            .WithTags("BillingEndpoints");

        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = admin, AuthenticationSchemes = scheme)] (int subscriptionId, NextBillingDateRequestBody body, MaxioBilling billing, ILogger<AdminBillingEndpoints> log, CancellationToken ct) =>
                BillingHttp.Run(log, ct, async t => Results.Ok(SubscriptionView.From(await billing.SetNextBillingDateAsync(subscriptionId, body.Date, t)))))
            .Produces<SubscriptionView>().WithTags("BillingEndpoints");
    }
}

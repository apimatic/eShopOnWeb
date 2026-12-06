using System;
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

public record SubscribeRequest(string? PlanHandle);
public record SwitchPlanRequest(string? PlanHandle);
public record AddPlanRequest(string? Name, decimal? Price, int? BrandId);
public record AddCurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? Date);

internal static class BillingHttp
{
    public const string ADMIN = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    /// <summary>Runs a billing action; a refusal becomes its 4xx/5xx status with a reason.</summary>
    public static async Task<IResult> Run(Func<Task<IResult>> action)
    {
        try { return await action(); }
        catch (BillingException ex)
        {
            return Results.Json(new { statusCode = ex.Status, message = ex.Message }, statusCode: ex.Status);
        }
    }

    public static string? Caller(ClaimsPrincipal principal) =>
        string.IsNullOrWhiteSpace(principal.Identity?.Name) ? null : principal.Identity!.Name;
}

/// <summary>Feature 1: list the plans a shopper can subscribe to.</summary>
public class PlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (BillingService billing, CancellationToken ct) =>
                BillingHttp.Run(async () => Results.Ok(await billing.ListPlans(ct))))
            .Produces<PlanListDto>().WithTags("BillingEndpoints");
    }
}

/// <summary>Features 2-7: a shopper's subscriptions.</summary>
public class SubscriptionEndpoints : IEndpoint
{
    private const string Scheme = JwtBearerDefaults.AuthenticationScheme;

    private static Task<IResult> AsShopper(ClaimsPrincipal principal, Func<string, Task<IResult>> action) =>
        BillingHttp.Run(() => BillingHttp.Caller(principal) is { } who
            ? action(who)
            : Task.FromResult(Results.Json(new { statusCode = 401, message = "The token carries no user name." }, statusCode: 401)));

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = Scheme)]
            (SubscribeRequest request, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                AsShopper(user, async who =>
                {
                    var sub = await billing.Subscribe(who, request.PlanHandle, ct);
                    return Results.Created($"api/subscriptions/{sub.Id}", sub);
                }))
            .Produces<SubscriptionDto>(201).WithTags("BillingEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = Scheme)]
            (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                AsShopper(user, async who => Results.Ok(await billing.Get(who, subscriptionId, ct))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = Scheme)]
            (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                AsShopper(user, async who => Results.Ok(await billing.Pause(who, subscriptionId, ct))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = Scheme)]
            (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                AsShopper(user, async who => Results.Ok(await billing.Resume(who, subscriptionId, ct))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = Scheme)]
            (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                AsShopper(user, async who => Results.Ok(await billing.Cancel(who, subscriptionId, ct))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = Scheme)]
            (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                AsShopper(user, async who => Results.Ok(await billing.Restart(who, subscriptionId, ct))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = Scheme)]
            (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                AsShopper(user, async who => Results.Ok(await billing.Switch(who, subscriptionId, request.PlanHandle, ct))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = Scheme)]
            (int subscriptionId, string? date, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                AsShopper(user, async who => Results.Ok(await billing.Usage(who, subscriptionId, date, ct))))
            .Produces<UsageDto>().WithTags("BillingEndpoints");
    }
}

/// <summary>Features 8-10: staff-only billing administration.</summary>
public class AdminBillingEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BillingHttp.ADMIN, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (AddPlanRequest request, BillingService billing, CancellationToken ct) =>
                BillingHttp.Run(async () =>
                {
                    var plan = await billing.AddPlan(request.Name, request.Price, request.BrandId, ct);
                    return Results.Created("api/plans", plan);
                }))
            .Produces<PlanDto>(201).WithTags("BillingEndpoints");

        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = BillingHttp.ADMIN, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (int planId, AddCurrencyPriceRequest request, BillingService billing, CancellationToken ct) =>
                BillingHttp.Run(async () => Results.Ok(await billing.AddCurrencyPrice(planId, request.Currency, request.Price, ct))))
            .Produces<CurrencyPriceDto>().WithTags("BillingEndpoints");

        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = BillingHttp.ADMIN, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (int subscriptionId, NextBillingDateRequest request, BillingService billing, CancellationToken ct) =>
                BillingHttp.Run(async () => Results.Ok(await billing.SetNextBillingDate(subscriptionId, request.Date, ct))))
            .Produces<NextBillingDto>().WithTags("BillingEndpoints");
    }
}

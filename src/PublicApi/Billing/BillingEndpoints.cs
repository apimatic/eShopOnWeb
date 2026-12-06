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

/// <summary>Turns a <see cref="BillingException"/> into a 4xx/5xx answer carrying the reason.</summary>
internal static class BillingResults
{
    public static async Task<IResult> Run(Func<Task<IResult>> work)
    {
        try
        {
            return await work();
        }
        catch (BillingException ex)
        {
            return Results.Json(new { statusCode = ex.StatusCode, message = ex.Message }, statusCode: ex.StatusCode);
        }
    }
}

/// <summary>Shopper endpoints: plans, subscribe, page, pause/resume, cancel/restart, switch, usage.</summary>
public class ShopperBillingEndpoints : IEndpoint
{
    private const string Bearer = JwtBearerDefaults.AuthenticationScheme;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = Bearer)] (MaxioBillingService billing, CancellationToken ct) =>
                BillingResults.Run(async () => Results.Ok(await billing.ListPlansAsync(ct))))
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = Bearer)] (SubscribeRequest request, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                BillingResults.Run(async () =>
                {
                    var dto = await billing.SubscribeAsync(MaxioBillingService.CallerReference(user), request.PlanHandle, ct);
                    return Results.Created($"api/subscriptions/{dto.SubscriptionId}", dto);
                }))
            .WithTags("BillingEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = Bearer)] (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                BillingResults.Run(async () =>
                    Results.Ok(await billing.GetAsync(MaxioBillingService.CallerReference(user), subscriptionId, ct))))
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = Bearer)] (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                BillingResults.Run(async () =>
                    Results.Ok(await billing.PauseAsync(MaxioBillingService.CallerReference(user), subscriptionId, ct))))
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = Bearer)] (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                BillingResults.Run(async () =>
                    Results.Ok(await billing.ResumeAsync(MaxioBillingService.CallerReference(user), subscriptionId, ct))))
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = Bearer)] (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                BillingResults.Run(async () =>
                    Results.Ok(await billing.CancelAsync(MaxioBillingService.CallerReference(user), subscriptionId, ct))))
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = Bearer)] (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                BillingResults.Run(async () =>
                    Results.Ok(await billing.RestartAsync(MaxioBillingService.CallerReference(user), subscriptionId, ct))))
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = Bearer)] (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                BillingResults.Run(async () =>
                    Results.Ok(await billing.SwitchAsync(MaxioBillingService.CallerReference(user), subscriptionId, request.PlanHandle, ct))))
            .WithTags("BillingEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = Bearer)] (int subscriptionId, string? date, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                BillingResults.Run(async () =>
                    Results.Ok(await billing.UsageAsync(MaxioBillingService.CallerReference(user), subscriptionId, date, ct))))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Staff endpoints (administrator role): new plans, currency prices, next billing date.</summary>
public class AdminBillingEndpoints : IEndpoint
{
    private const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    private const string Bearer = JwtBearerDefaults.AuthenticationScheme;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = Admins, AuthenticationSchemes = Bearer)] (CreatePlanRequest request, MaxioBillingService billing, CancellationToken ct) =>
                BillingResults.Run(async () =>
                {
                    var dto = await billing.CreatePlanAsync(request, ct);
                    return Results.Created($"api/admin/plans/{dto.PlanId}", dto);
                }))
            .WithTags("BillingEndpoints");

        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = Admins, AuthenticationSchemes = Bearer)] (int planId, CurrencyPriceRequest request, MaxioBillingService billing, CancellationToken ct) =>
                BillingResults.Run(async () => Results.Ok(await billing.SetCurrencyPriceAsync(planId, request, ct))))
            .WithTags("BillingEndpoints");

        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = Admins, AuthenticationSchemes = Bearer)] (int subscriptionId, NextBillingDateRequest request, MaxioBillingService billing, CancellationToken ct) =>
                BillingResults.Run(async () => Results.Ok(await billing.SetNextBillingDateAsync(subscriptionId, request.NextBillingDate, ct))))
            .WithTags("BillingEndpoints");
    }
}

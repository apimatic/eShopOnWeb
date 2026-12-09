using System;
using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record SubscribeRequest(string? PlanHandle);
public record SwitchPlanRequest(string? PlanHandle);
public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, JsonElement? Brand);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? Date);

/// <summary>
/// Subscription billing endpoints (Maxio is the billing system of record). The caller's identity and role come from the JWT.
/// </summary>
public class BillingEndpoints : IEndpoint
{
    private const string ADMIN = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    private const string JWT = JwtBearerDefaults.AuthenticationScheme;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        // Shopper endpoints (any signed-in user)
        app.MapGet("api/plans", [Authorize(AuthenticationSchemes = JWT)] (MaxioBillingService s, CancellationToken ct) =>
            Run(async () => Results.Ok(await s.ListPlansAsync()))).WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions", [Authorize(AuthenticationSchemes = JWT)] (SubscribeRequest r, ClaimsPrincipal u, MaxioBillingService s, CancellationToken ct) =>
            Run(async () =>
            {
                var dto = await s.SubscribeAsync(User(u), r?.PlanHandle, ct);
                return Results.Created($"api/subscriptions/{dto.Id}", dto);
            })).WithTags("BillingEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}", [Authorize(AuthenticationSchemes = JWT)] (int subscriptionId, ClaimsPrincipal u, MaxioBillingService s, CancellationToken ct) =>
            Run(async () => Results.Ok(await s.GetOwnedAsync(User(u), subscriptionId, ct)))).WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/pause", [Authorize(AuthenticationSchemes = JWT)] (int subscriptionId, ClaimsPrincipal u, MaxioBillingService s, CancellationToken ct) =>
            Run(async () => Results.Ok(await s.PauseAsync(User(u), subscriptionId, ct)))).WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/resume", [Authorize(AuthenticationSchemes = JWT)] (int subscriptionId, ClaimsPrincipal u, MaxioBillingService s, CancellationToken ct) =>
            Run(async () => Results.Ok(await s.ResumeAsync(User(u), subscriptionId, ct)))).WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel", [Authorize(AuthenticationSchemes = JWT)] (int subscriptionId, ClaimsPrincipal u, MaxioBillingService s, CancellationToken ct) =>
            Run(async () => Results.Ok(await s.CancelAsync(User(u), subscriptionId, ct)))).WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/restart", [Authorize(AuthenticationSchemes = JWT)] (int subscriptionId, ClaimsPrincipal u, MaxioBillingService s, CancellationToken ct) =>
            Run(async () => Results.Ok(await s.RestartAsync(User(u), subscriptionId, ct)))).WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/switch", [Authorize(AuthenticationSchemes = JWT)] (int subscriptionId, SwitchPlanRequest r, ClaimsPrincipal u, MaxioBillingService s, CancellationToken ct) =>
            Run(async () => Results.Ok(await s.SwitchAsync(User(u), subscriptionId, r?.PlanHandle, ct)))).WithTags("BillingEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}/usage", [Authorize(AuthenticationSchemes = JWT)] (int subscriptionId, string? date, ClaimsPrincipal u, MaxioBillingService s, CancellationToken ct) =>
            Run(async () =>
            {
                if (!DateOnly.TryParseExact(date ?? "", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                    throw new BillingException(400, "date is required and must be a real calendar date formatted YYYY-MM-DD.");
                return Results.Ok(await s.UsageForDayAsync(User(u), subscriptionId, day, ct));
            })).WithTags("BillingEndpoints");

        // Staff endpoints (administrators)
        app.MapPost("api/admin/plans", [Authorize(Roles = ADMIN, AuthenticationSchemes = JWT)] (CreatePlanRequest r, MaxioBillingService s, CancellationToken ct) =>
            Run(async () =>
            {
                string? brand = r?.Brand is { ValueKind: JsonValueKind.String or JsonValueKind.Number } b ? b.ToString() : null;
                var dto = await s.CreatePlanAsync(r?.Name, r?.MonthlyPrice, brand, ct);
                return Results.Created($"api/plans/{dto.PlanId}", dto);
            })).WithTags("BillingEndpoints");

        app.MapPost("api/admin/plans/{planId:int}/currency-prices", [Authorize(Roles = ADMIN, AuthenticationSchemes = JWT)] (int planId, CurrencyPriceRequest r, MaxioBillingService s, CancellationToken ct) =>
            Run(async () => Results.Ok(await s.SetCurrencyPriceAsync(planId, r?.Currency, r?.Price, ct)))).WithTags("BillingEndpoints");

        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date", [Authorize(Roles = ADMIN, AuthenticationSchemes = JWT)] (int subscriptionId, NextBillingDateRequest r, MaxioBillingService s, CancellationToken ct) =>
            Run(async () => Results.Ok(await s.SetNextBillingDateAsync(subscriptionId, r?.Date, ct)))).WithTags("BillingEndpoints");
    }

    private static string User(ClaimsPrincipal u)
    {
        var name = u.FindFirst(ClaimTypes.Name)?.Value;
        if (string.IsNullOrWhiteSpace(name))
            throw new BillingException(401, "The token carries no user name.");
        return name;
    }

    /// <summary>Runs a handler; every refusal becomes a 4xx/5xx with a reason.</summary>
    private static async Task<IResult> Run(Func<Task<IResult>> handler)
    {
        try
        {
            return await handler();
        }
        catch (BillingException ex)
        {
            return Results.Json(new ErrorDetails { StatusCode = ex.Status, Message = ex.Message }, statusCode: ex.Status);
        }
    }
}

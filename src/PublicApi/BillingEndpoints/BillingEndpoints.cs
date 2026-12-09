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

public record SubscribeRequest(string? PlanHandle);
public record SwitchPlanRequest(string? PlanHandle);
public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, int? BrandId);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? Date);

internal static class Caller
{
    public const string Jwt = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>The caller's identity comes from the JWT name claim.</summary>
    public static string Name(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.Name) is { Length: > 0 } n ? n
            : throw new BillingException(401, "The token carries no user identity.");
}

/// <summary>Shopper-facing subscription endpoints.</summary>
public class SubscriptionEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        const string Tag = "BillingEndpoints";

        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async (BillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.ListPlansAsync(ct))).WithTags(Tag);

        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async (SubscribeRequest request, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
            {
                var dto = await svc.SubscribeAsync(Caller.Name(user), request.PlanHandle, ct);
                return Results.Created($"api/subscriptions/{dto.Id}", dto);
            }).WithTags(Tag);

        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async (int subscriptionId, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.GetAsync(Caller.Name(user), subscriptionId, ct))).WithTags(Tag);

        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async (int subscriptionId, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.PauseAsync(Caller.Name(user), subscriptionId, ct))).WithTags(Tag);

        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async (int subscriptionId, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.ResumeAsync(Caller.Name(user), subscriptionId, ct))).WithTags(Tag);

        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async (int subscriptionId, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.CancelAsync(Caller.Name(user), subscriptionId, ct))).WithTags(Tag);

        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async (int subscriptionId, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.RestartAsync(Caller.Name(user), subscriptionId, ct))).WithTags(Tag);

        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.SwitchAsync(Caller.Name(user), subscriptionId, request.PlanHandle, ct))).WithTags(Tag);

        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async (int subscriptionId, string? date, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.UsageForDayAsync(Caller.Name(user), subscriptionId, date, ct))).WithTags(Tag);
    }
}

/// <summary>Staff-only billing endpoints (Administrators role).</summary>
public class BillingAdminEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        const string Tag = "BillingAdminEndpoints";
        const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

        app.MapPost("api/admin/plans",
            [Authorize(Roles = Admin, AuthenticationSchemes = Caller.Jwt)] async (CreatePlanRequest request, BillingService svc, CancellationToken ct) =>
            {
                var plan = await svc.CreatePlanAsync(request.Name, request.MonthlyPrice, request.BrandId, ct);
                return Results.Created($"api/plans", plan);
            }).WithTags(Tag);

        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = Admin, AuthenticationSchemes = Caller.Jwt)] async (int planId, CurrencyPriceRequest request, BillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.SetCurrencyPriceAsync(planId, request.Currency, request.Price, ct))).WithTags(Tag);

        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = Admin, AuthenticationSchemes = Caller.Jwt)] async (int subscriptionId, NextBillingDateRequest request, BillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.SetNextBillingDateAsync(subscriptionId, request.Date, ct))).WithTags(Tag);
    }
}

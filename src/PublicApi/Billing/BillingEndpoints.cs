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

public record PlanHandleRequest(string? PlanHandle);
public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, int? BrandId, string? Brand);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? NextBillingDate);

/// <summary>Shopper-facing subscription endpoints. The caller is the JWT's name claim.</summary>
public class BillingEndpoints : IEndpoint
{
    private const string JWT = JwtBearerDefaults.AuthenticationScheme;

    private static string? Caller(ClaimsPrincipal user) => user.FindFirstValue(ClaimTypes.Name);

    private static IResult Unauthenticated() => Results.Unauthorized();

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = JWT)] async (BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.ListPlansAsync(ct)))
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JWT)] async (PlanHandleRequest request, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                Caller(user) is { } name ? Results.Ok(await billing.SubscribeAsync(name, request.PlanHandle, ct)) : Unauthenticated())
            .WithTags("BillingEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = JWT)] async (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                Caller(user) is { } name ? Results.Ok(await billing.GetSubscriptionAsync(name, subscriptionId, ct)) : Unauthenticated())
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = JWT)] async (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                Caller(user) is { } name ? Results.Ok(await billing.PauseAsync(name, subscriptionId, ct)) : Unauthenticated())
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = JWT)] async (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                Caller(user) is { } name ? Results.Ok(await billing.ResumeAsync(name, subscriptionId, ct)) : Unauthenticated())
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = JWT)] async (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                Caller(user) is { } name ? Results.Ok(await billing.CancelAsync(name, subscriptionId, ct)) : Unauthenticated())
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = JWT)] async (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                Caller(user) is { } name ? Results.Ok(await billing.RestartAsync(name, subscriptionId, ct)) : Unauthenticated())
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JWT)] async (int subscriptionId, PlanHandleRequest request, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                Caller(user) is { } name ? Results.Ok(await billing.SwitchAsync(name, subscriptionId, request.PlanHandle, ct)) : Unauthenticated())
            .WithTags("BillingEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = JWT)] async (int subscriptionId, string? date, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                Caller(user) is { } name ? Results.Ok(await billing.UsageAsync(name, subscriptionId, date, ct)) : Unauthenticated())
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Staff-only billing endpoints (the Administrators role).</summary>
public class BillingAdminEndpoints : IEndpoint
{
    private const string ADMIN = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    private const string JWT = JwtBearerDefaults.AuthenticationScheme;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = ADMIN, AuthenticationSchemes = JWT)] async (CreatePlanRequest request, BillingService billing, CancellationToken ct) =>
            {
                var plan = await billing.AddPlanAsync(request.Name, request.MonthlyPrice, request.BrandId, request.Brand, ct);
                return Results.Created($"api/admin/plans/{plan.Id}", plan);
            })
            .WithTags("BillingAdminEndpoints");

        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = ADMIN, AuthenticationSchemes = JWT)] async (int planId, CurrencyPriceRequest request, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.SetCurrencyPriceAsync(planId, request.Currency, request.Price, ct)))
            .WithTags("BillingAdminEndpoints");

        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = ADMIN, AuthenticationSchemes = JWT)] async (int subscriptionId, NextBillingDateRequest request, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.SetNextBillingDateAsync(subscriptionId, request.NextBillingDate, ct)))
            .WithTags("BillingAdminEndpoints");
    }
}

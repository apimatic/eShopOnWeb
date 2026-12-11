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

public class SubscribeRequest { public string? PlanHandle { get; set; } }
public class SwitchPlanRequest { public string? PlanHandle { get; set; } }
public class CreatePlanRequest
{
    public string? Name { get; set; }
    public decimal? Price { get; set; }
    /// <summary>Brand name or id of a brand in the shop's catalog.</summary>
    public string? Brand { get; set; }
    public int? BrandId { get; set; }
}
public class CurrencyPriceRequest { public string? Currency { get; set; } public decimal? Price { get; set; } }
public class NextBillingDateRequest { public string? Date { get; set; } }

/// <summary>Subscription billing endpoints. Identity and role come from the JWT; Maxio is the system of record.</summary>
public class BillingEndpoints : IEndpoint
{
    private const string Jwt = JwtBearerDefaults.AuthenticationScheme;
    private const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    private static string UserOf(ClaimsPrincipal user) =>
        user.Identity?.Name ?? throw new BillingException(401, "The token carries no user name.");

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = Jwt)] async (BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.ListPlansAsync(ct)))
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = Jwt)] async (SubscribeRequest request, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
            {
                var dto = await billing.SubscribeAsync(UserOf(user), request.PlanHandle, ct);
                return Results.Created($"api/subscriptions/{dto.Id}", dto);
            }).WithTags("BillingEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = Jwt)] async (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.GetAsync(UserOf(user), subscriptionId, ct)))
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = Jwt)] async (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.PauseAsync(UserOf(user), subscriptionId, ct)))
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = Jwt)] async (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.ResumeAsync(UserOf(user), subscriptionId, ct)))
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = Jwt)] async (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.CancelAsync(UserOf(user), subscriptionId, ct)))
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = Jwt)] async (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.RestartAsync(UserOf(user), subscriptionId, ct)))
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = Jwt)] async (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.SwitchAsync(UserOf(user), subscriptionId, request.PlanHandle, ct)))
            .WithTags("BillingEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = Jwt)] async (int subscriptionId, string? date, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.UsageAsync(UserOf(user), subscriptionId, date, ct)))
            .WithTags("BillingEndpoints");

        app.MapPost("api/admin/plans",
            [Authorize(Roles = Admins, AuthenticationSchemes = Jwt)] async (CreatePlanRequest request, BillingService billing, CancellationToken ct) =>
            {
                var plan = await billing.CreatePlanAsync(request.Name, request.Price, request.Brand, request.BrandId, ct);
                return Results.Created($"api/plans/{plan.PlanId}", plan);
            }).WithTags("BillingEndpoints");

        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = Admins, AuthenticationSchemes = Jwt)] async (int planId, CurrencyPriceRequest request, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.SetCurrencyPriceAsync(planId, request.Currency, request.Price, ct)))
            .WithTags("BillingEndpoints");

        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = Admins, AuthenticationSchemes = Jwt)] async (int subscriptionId, NextBillingDateRequest request, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.SetNextBillingDateAsync(subscriptionId, request.Date, ct)))
            .WithTags("BillingEndpoints");
    }
}

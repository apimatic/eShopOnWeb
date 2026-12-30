using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Billing;

// Shopper endpoints: the caller's identity comes from the JWT. Staff endpoints add the administrator role.
// Each endpoint is a thin shell: all Maxio work lives in MaxioBilling.

internal static class Auth
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
}

/// <summary>F1: the plans a shopper can subscribe to.</summary>
public class PlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
                [Authorize(AuthenticationSchemes = Auth.Scheme)] (MaxioBilling billing, CancellationToken ct) =>
                    BillingResults.RunAsync(async () => Results.Ok(new { plans = await billing.ListPlans(ct) })))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>F2: subscribe the signed-in shopper to a plan (no card details).</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
                [Authorize(AuthenticationSchemes = Auth.Scheme)] (SubscribeRequest request, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                    BillingResults.RunAsync(async () =>
                    {
                        var sub = await billing.Subscribe(BillingResults.Identity(user), request.PlanHandle, ct);
                        return Results.Created($"api/subscriptions/{sub.Id}", sub);
                    }))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>F3: one of the shopper's subscriptions, with the paid flag.</summary>
public class SubscriptionGetEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}",
                [Authorize(AuthenticationSchemes = Auth.Scheme)] (string subscriptionId, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                    BillingResults.RunAsync(async () => Results.Ok(await billing.GetSubscription(
                        BillingResults.Identity(user), BillingResults.ParseId(subscriptionId, "subscription"), ct))))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>F4 + F5 + F6: pause, resume, cancel, restart and switch plan.</summary>
public class SubscriptionActionEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/pause",
                [Authorize(AuthenticationSchemes = Auth.Scheme)] (string subscriptionId, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                    BillingResults.RunAsync(async () => Results.Ok(await billing.Pause(
                        BillingResults.Identity(user), BillingResults.ParseId(subscriptionId, "subscription"), ct))))
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId}/resume",
                [Authorize(AuthenticationSchemes = Auth.Scheme)] (string subscriptionId, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                    BillingResults.RunAsync(async () => Results.Ok(await billing.Resume(
                        BillingResults.Identity(user), BillingResults.ParseId(subscriptionId, "subscription"), ct))))
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
                [Authorize(AuthenticationSchemes = Auth.Scheme)] (string subscriptionId, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                    BillingResults.RunAsync(async () => Results.Ok(await billing.Cancel(
                        BillingResults.Identity(user), BillingResults.ParseId(subscriptionId, "subscription"), ct))))
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId}/restart",
                [Authorize(AuthenticationSchemes = Auth.Scheme)] (string subscriptionId, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                    BillingResults.RunAsync(async () => Results.Ok(await billing.Restart(
                        BillingResults.Identity(user), BillingResults.ParseId(subscriptionId, "subscription"), ct))))
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId}/switch",
                [Authorize(AuthenticationSchemes = Auth.Scheme)] (string subscriptionId, SwitchRequest request, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                    BillingResults.RunAsync(async () => Results.Ok(await billing.Switch(
                        BillingResults.Identity(user), BillingResults.ParseId(subscriptionId, "subscription"), request.PlanHandle, ct))))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>F7: metered usage on one day.</summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}/usage",
                [Authorize(AuthenticationSchemes = Auth.Scheme)] (string subscriptionId, string? date, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                    BillingResults.RunAsync(async () => Results.Ok(await billing.Usage(
                        BillingResults.Identity(user), BillingResults.ParseId(subscriptionId, "subscription"), date, ct))))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>F8 + F9 + F10: staff endpoints.</summary>
public class BillingAdminEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
                [Authorize(Roles = Auth.Admin, AuthenticationSchemes = Auth.Scheme)] (AddPlanRequest request, IReadRepository<CatalogBrand> brands, MaxioBilling billing, CancellationToken ct) =>
                    BillingResults.RunAsync(async () =>
                    {
                        var plan = await billing.AddPlan(request, await brands.ListAsync(ct), ct);
                        return Results.Created($"api/plans/{plan.Handle}", plan);
                    }))
            .WithTags("BillingEndpoints");

        app.MapPost("api/admin/plans/{planId}/currency-prices",
                [Authorize(Roles = Auth.Admin, AuthenticationSchemes = Auth.Scheme)] (string planId, CurrencyPriceRequest request, MaxioBilling billing, CancellationToken ct) =>
                    BillingResults.RunAsync(async () => Results.Ok(new
                    {
                        currencyPrices = await billing.PriceInCurrency(BillingResults.ParseId(planId, "plan"), request, ct)
                    })))
            .WithTags("BillingEndpoints");

        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
                [Authorize(Roles = Auth.Admin, AuthenticationSchemes = Auth.Scheme)] (string subscriptionId, NextBillingDateRequest request, MaxioBilling billing, CancellationToken ct) =>
                    BillingResults.RunAsync(async () => Results.Ok(await billing.SetNextBillingDate(
                        BillingResults.ParseId(subscriptionId, "subscription"), request.Date, ct))))
            .WithTags("BillingEndpoints");
    }
}

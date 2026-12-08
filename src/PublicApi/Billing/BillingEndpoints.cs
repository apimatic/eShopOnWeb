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

/// <summary>
/// Subscription billing endpoints (Maxio is the system of record). The caller's identity is the JWT name claim;
/// staff routes require the Administrators role.
/// </summary>
public class BillingEndpoints : IEndpoint
{
    private const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    private const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    private const string Tag = "BillingEndpoints";

    public void AddRoute(IEndpointRouteBuilder app)
    {
        // shopper
        app.MapGet("api/plans", [Authorize(AuthenticationSchemes = Scheme)] (BillingService b, CancellationToken ct) =>
            Respond(() => b.ListPlans(ct))).WithTags(Tag);

        app.MapPost("api/subscriptions", [Authorize(AuthenticationSchemes = Scheme)] (SubscribeRequest r, ClaimsPrincipal u, BillingService b, CancellationToken ct) =>
            Respond(async () => Results.Json(await b.Subscribe(Name(u), r?.PlanHandle, ct), statusCode: 201))).WithTags(Tag);

        app.MapGet("api/subscriptions/{subscriptionId}", [Authorize(AuthenticationSchemes = Scheme)] (string subscriptionId, ClaimsPrincipal u, BillingService b, CancellationToken ct) =>
            Respond(() => b.GetSubscription(Name(u), Id(subscriptionId), ct))).WithTags(Tag);

        app.MapPost("api/subscriptions/{subscriptionId}/pause", [Authorize(AuthenticationSchemes = Scheme)] (string subscriptionId, ClaimsPrincipal u, BillingService b, CancellationToken ct) =>
            Respond(() => b.Pause(Name(u), Id(subscriptionId), ct))).WithTags(Tag);

        app.MapPost("api/subscriptions/{subscriptionId}/resume", [Authorize(AuthenticationSchemes = Scheme)] (string subscriptionId, ClaimsPrincipal u, BillingService b, CancellationToken ct) =>
            Respond(() => b.Resume(Name(u), Id(subscriptionId), ct))).WithTags(Tag);

        app.MapPost("api/subscriptions/{subscriptionId}/cancel", [Authorize(AuthenticationSchemes = Scheme)] (string subscriptionId, ClaimsPrincipal u, BillingService b, CancellationToken ct) =>
            Respond(() => b.Cancel(Name(u), Id(subscriptionId), ct))).WithTags(Tag);

        app.MapPost("api/subscriptions/{subscriptionId}/restart", [Authorize(AuthenticationSchemes = Scheme)] (string subscriptionId, ClaimsPrincipal u, BillingService b, CancellationToken ct) =>
            Respond(() => b.Restart(Name(u), Id(subscriptionId), ct))).WithTags(Tag);

        app.MapPost("api/subscriptions/{subscriptionId}/switch", [Authorize(AuthenticationSchemes = Scheme)] (string subscriptionId, SwitchRequest r, ClaimsPrincipal u, BillingService b, CancellationToken ct) =>
            Respond(() => b.Switch(Name(u), Id(subscriptionId), r?.PlanHandle, ct))).WithTags(Tag);

        app.MapGet("api/subscriptions/{subscriptionId}/usage", [Authorize(AuthenticationSchemes = Scheme)] (string subscriptionId, string? date, ClaimsPrincipal u, BillingService b, CancellationToken ct) =>
            Respond(() => b.Usage(Name(u), Id(subscriptionId), date, ct))).WithTags(Tag);

        // staff
        app.MapPost("api/admin/plans", [Authorize(Roles = Admin, AuthenticationSchemes = Scheme)] (CreatePlanRequest r, BillingService b, CancellationToken ct) =>
            Respond(async () => Results.Json(await b.CreatePlan(r ?? new CreatePlanRequest(null, null, null), ct), statusCode: 201))).WithTags(Tag);

        app.MapPost("api/admin/plans/{planId}/currency-prices", [Authorize(Roles = Admin, AuthenticationSchemes = Scheme)] (string planId, CurrencyPriceRequest r, BillingService b, CancellationToken ct) =>
            Respond(() => b.SetCurrencyPrice(Id(planId), r ?? new CurrencyPriceRequest(null, null), ct))).WithTags(Tag);

        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date", [Authorize(Roles = Admin, AuthenticationSchemes = Scheme)] (string subscriptionId, NextBillingDateRequest r, BillingService b, CancellationToken ct) =>
            Respond(() => b.SetNextBillingDate(Id(subscriptionId), r?.Date, ct))).WithTags(Tag);
    }

    private static string Name(ClaimsPrincipal u) =>
        u.FindFirstValue(ClaimTypes.Name) ?? throw new BillingException(401, "The token carries no user name.");

    private static int Id(string raw) =>
        int.TryParse(raw, out var id) && id > 0 ? id : throw new BillingException(400, $"'{raw}' is not a valid id.");

    private static async Task<IResult> Respond<T>(Func<Task<T>> action)
    {
        try
        {
            var result = await action();
            return result is IResult r ? r : Results.Ok(result);
        }
        catch (BillingException ex)
        {
            return Results.Json(new { status = ex.Status, reason = ex.Message }, statusCode: ex.Status);
        }
    }
}

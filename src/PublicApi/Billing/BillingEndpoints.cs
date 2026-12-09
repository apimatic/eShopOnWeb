using System.Security.Claims;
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

internal static class BillingHttp
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    public static string? UserName(ClaimsPrincipal user) => user.FindFirst(ClaimTypes.Name)?.Value;

    public static async Task<IResult> Run<T>(ClaimsPrincipal? user, bool needsUser, System.Func<string, Task<T>> work, System.Func<T, IResult>? ok = null)
    {
        string name = "";
        if (needsUser)
        {
            name = UserName(user!) ?? "";
            if (string.IsNullOrWhiteSpace(name))
                return Fail(401, "The token carries no user name.");
        }
        try
        {
            var result = await work(name);
            return ok is null ? Results.Ok(result) : ok(result);
        }
        catch (BillingException ex)
        {
            return Fail(ex.Status, ex.Message);
        }
    }

    public static IResult Fail(int status, string message) =>
        Results.Json(new ErrorDetails { StatusCode = status, Message = message }, statusCode: status);
}

/// <summary>Plans, subscriptions and usage for the signed-in shopper.</summary>
public class SubscriptionEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        var auth = new AuthorizeAttribute { AuthenticationSchemes = BillingHttp.Scheme };

        app.MapGet("api/plans", (ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                BillingHttp.Run(user, true, _ => svc.ListPlans(ct)))
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = BillingHttp.Scheme })
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions", (SubscribeRequest request, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                BillingHttp.Run(user, true, n => svc.Subscribe(n, request.PlanHandle, ct),
                    s => Results.Created($"api/subscriptions/{s.Id}", s)))
            .RequireAuthorization(auth).WithTags("BillingEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}", (int subscriptionId, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                BillingHttp.Run(user, true, n => svc.GetSubscription(n, subscriptionId, ct)))
            .RequireAuthorization(auth).WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/pause", (int subscriptionId, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                BillingHttp.Run(user, true, n => svc.Pause(n, subscriptionId, ct)))
            .RequireAuthorization(auth).WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/resume", (int subscriptionId, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                BillingHttp.Run(user, true, n => svc.Resume(n, subscriptionId, ct)))
            .RequireAuthorization(auth).WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel", (int subscriptionId, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                BillingHttp.Run(user, true, n => svc.Cancel(n, subscriptionId, ct)))
            .RequireAuthorization(auth).WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/restart", (int subscriptionId, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                BillingHttp.Run(user, true, n => svc.Restart(n, subscriptionId, ct)))
            .RequireAuthorization(auth).WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/switch", (int subscriptionId, SwitchRequest request, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                BillingHttp.Run(user, true, n => svc.Switch(n, subscriptionId, request.PlanHandle, ct)))
            .RequireAuthorization(auth).WithTags("BillingEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}/usage", (int subscriptionId, string? date, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                BillingHttp.Run(user, true, n => svc.UsageForDay(n, subscriptionId, date, ct)))
            .RequireAuthorization(auth).WithTags("BillingEndpoints");
    }
}

/// <summary>Staff (Administrators) billing endpoints.</summary>
public class AdminBillingEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        var admin = new AuthorizeAttribute { Roles = BillingHttp.Admins, AuthenticationSchemes = BillingHttp.Scheme };

        app.MapPost("api/admin/plans", (CreatePlanRequest request, MaxioBillingService svc, CancellationToken ct) =>
                BillingHttp.Run<PlanCreatedDto>(null, false, _ => svc.CreatePlan(request, ct),
                    p => Results.Created($"api/plans", p)))
            .RequireAuthorization(admin).WithTags("BillingAdminEndpoints");

        app.MapPost("api/admin/plans/{planId:int}/currency-prices", (int planId, CurrencyPriceRequest request, MaxioBillingService svc, CancellationToken ct) =>
                BillingHttp.Run<CurrencyPriceDto>(null, false, _ => svc.AddCurrencyPrice(planId, request, ct),
                    p => Results.Created($"api/admin/plans/{planId}/currency-prices", p)))
            .RequireAuthorization(admin).WithTags("BillingAdminEndpoints");

        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date", (int subscriptionId, NextBillingDateRequest request, MaxioBillingService svc, CancellationToken ct) =>
                BillingHttp.Run<SubscriptionDto>(null, false, _ => svc.SetNextBillingDate(subscriptionId, request.Date, ct)))
            .RequireAuthorization(admin).WithTags("BillingAdminEndpoints");
    }
}

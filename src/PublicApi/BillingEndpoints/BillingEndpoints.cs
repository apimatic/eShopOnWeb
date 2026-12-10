using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

internal static class Billing
{
    public const string Jwt = JwtBearerDefaults.AuthenticationScheme;
    public const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    /// <summary>Runs a billing action; an app-level refusal becomes a 4xx (or 5xx) with a reason.</summary>
    public static async Task<IResult> Run(Func<Task<object>> action, int successStatus = 200)
    {
        try
        {
            var body = await action();
            return successStatus == 201 ? Results.Json(body, statusCode: 201) : Results.Ok(body);
        }
        catch (BillingException ex)
        {
            return Fail(ex.StatusCode, ex.Message);
        }
    }

    public static IResult Fail(int status, string message) =>
        Results.Json(new ErrorDetails { StatusCode = status, Message = message }, statusCode: status);

    /// <summary>The caller's identity comes from the JWT only.</summary>
    public static string? User(ClaimsPrincipal principal) => principal.Identity?.Name;

    public static Task<IResult> Act(string rawId, ClaimsPrincipal user, Func<string, int, Task<SubscriptionDto>> f)
    {
        if (!int.TryParse(rawId, out var id)) return Task.FromResult(Fail(400, "subscriptionId must be a number."));
        if (User(user) is not { } name) return Task.FromResult(Fail(401, "No identity in the token."));
        return Run(async () => await f(name, id));
    }
}

/// <summary>Lists the plans a shopper can subscribe to</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = Billing.Jwt)] (MaxioBillingService svc, CancellationToken ct) =>
                Billing.Run(async () => await svc.ListPlansAsync(ct)))
            .Produces<PlanListDto>().WithTags("BillingEndpoints");
}

/// <summary>Subscribes the signed-in shopper to a plan, without card details</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = Billing.Jwt)] (SubscribeRequest request, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                Billing.User(user) is { } name
                    ? Billing.Run(async () => await svc.SubscribeAsync(name, request.PlanHandle, ct), 201)
                    : Task.FromResult(Billing.Fail(401, "No identity in the token.")))
            .Produces<SubscriptionDto>(201).WithTags("BillingEndpoints");
}

/// <summary>Shows one of the caller's subscriptions</summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscriptions/{subscriptionId}",
            [Authorize(AuthenticationSchemes = Billing.Jwt)] (string subscriptionId, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                Billing.Act(subscriptionId, user, (n, id) => svc.GetAsync(n, id, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

public class PauseSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId}/pause",
            [Authorize(AuthenticationSchemes = Billing.Jwt)] (string subscriptionId, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                Billing.Act(subscriptionId, user, (n, id) => svc.PauseAsync(n, id, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

public class ResumeSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId}/resume",
            [Authorize(AuthenticationSchemes = Billing.Jwt)] (string subscriptionId, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                Billing.Act(subscriptionId, user, (n, id) => svc.ResumeAsync(n, id, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = Billing.Jwt)] (string subscriptionId, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                Billing.Act(subscriptionId, user, (n, id) => svc.CancelAsync(n, id, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

public class RestartSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId}/restart",
            [Authorize(AuthenticationSchemes = Billing.Jwt)] (string subscriptionId, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                Billing.Act(subscriptionId, user, (n, id) => svc.RestartAsync(n, id, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

public class SwitchSubscriptionPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = Billing.Jwt)] (string subscriptionId, SubscribeRequest request, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                Billing.Act(subscriptionId, user, (n, id) => svc.SwitchAsync(n, id, request.PlanHandle, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscriptions/{subscriptionId}/usage",
            [Authorize(AuthenticationSchemes = Billing.Jwt)] (string subscriptionId, string? date, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
            {
                if (!int.TryParse(subscriptionId, out var id)) return Task.FromResult(Billing.Fail(400, "subscriptionId must be a number."));
                if (Billing.User(user) is not { } name) return Task.FromResult(Billing.Fail(401, "No identity in the token."));
                return Billing.Run(async () => await svc.UsageAsync(name, id, date, ct));
            })
            .Produces<UsageForDayDto>().WithTags("BillingEndpoints");
}

/// <summary>Staff: adds a plan</summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/admin/plans",
            [Authorize(Roles = Billing.Admins, AuthenticationSchemes = Billing.Jwt)] (CreatePlanRequest request, MaxioBillingService svc, CancellationToken ct) =>
                Billing.Run(async () => await svc.CreatePlanAsync(request, ct), 201))
            .Produces<PlanDto>(201).WithTags("BillingEndpoints");
}

/// <summary>Staff: prices a plan in another currency</summary>
public class AddCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = Billing.Admins, AuthenticationSchemes = Billing.Jwt)] (string planId, CurrencyPriceRequest request, MaxioBillingService svc, CancellationToken ct) =>
                int.TryParse(planId, out var id)
                    ? Billing.Run(async () => await svc.AddCurrencyPriceAsync(id, request, ct))
                    : Task.FromResult(Billing.Fail(400, "planId must be a number.")))
            .Produces<CurrencyPriceDto>().WithTags("BillingEndpoints");
}

/// <summary>Staff: sets the date a subscriber is next billed</summary>
public class SetNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
            [Authorize(Roles = Billing.Admins, AuthenticationSchemes = Billing.Jwt)] (string subscriptionId, NextBillingDateRequest request, MaxioBillingService svc, CancellationToken ct) =>
                int.TryParse(subscriptionId, out var id)
                    ? Billing.Run(async () => await svc.SetNextBillingDateAsync(id, request.Date, ct))
                    : Task.FromResult(Billing.Fail(400, "subscriptionId must be a number.")))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

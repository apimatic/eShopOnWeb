using System;
using System.Globalization;
using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.MaxioEndpoints;

public record SubscribeRequest(string? PlanHandle);
public record SwitchPlanRequest(string? PlanHandle);
public record CreatePlanRequest(string? Name, long? MonthlyPriceInCents, int? BrandId);
public record CurrencyPriceRequest(string? Currency, int? Price);
public record NextBillingDateRequest(string? Date);

internal static class MaxioAuth
{
    public const string SHOPPER = "";
    public const string JWT = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>The caller's identity comes from the JWT only.</summary>
    public static string UserName(ClaimsPrincipal user) =>
        user.Identity?.Name ?? user.FindFirstValue(ClaimTypes.Name)
        ?? throw new MaxioException(401, "The token carries no user name.");
}

// Shopper endpoints: any signed-in user. Staff endpoints: the Administrators role the project already uses.

public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = MaxioAuth.JWT)] async (MaxioService s, CancellationToken ct) =>
                Results.Ok(await s.ListPlans(ct)))
            .WithTags("MaxioEndpoints");
}

public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = MaxioAuth.JWT)] async (SubscribeRequest r, ClaimsPrincipal user, MaxioService s, CancellationToken ct) =>
            {
                var dto = await s.Subscribe(MaxioAuth.UserName(user), r.PlanHandle, ct);
                return Results.Created($"api/subscriptions/{dto.Id}", dto);
            })
            .WithTags("MaxioEndpoints");
}

public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscriptions/{subscriptionId}",
            [Authorize(AuthenticationSchemes = MaxioAuth.JWT)] async (int subscriptionId, ClaimsPrincipal user, MaxioService s, CancellationToken ct) =>
                Results.Ok(await s.Get(MaxioAuth.UserName(user), subscriptionId, ct)))
            .WithTags("MaxioEndpoints");
}

public class PauseSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId}/pause",
            [Authorize(AuthenticationSchemes = MaxioAuth.JWT)] async (int subscriptionId, ClaimsPrincipal user, MaxioService s, CancellationToken ct) =>
                Results.Ok(await s.Pause(MaxioAuth.UserName(user), subscriptionId, ct)))
            .WithTags("MaxioEndpoints");
}

public class ResumeSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId}/resume",
            [Authorize(AuthenticationSchemes = MaxioAuth.JWT)] async (int subscriptionId, ClaimsPrincipal user, MaxioService s, CancellationToken ct) =>
                Results.Ok(await s.Resume(MaxioAuth.UserName(user), subscriptionId, ct)))
            .WithTags("MaxioEndpoints");
}

public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = MaxioAuth.JWT)] async (int subscriptionId, ClaimsPrincipal user, MaxioService s, CancellationToken ct) =>
                Results.Ok(await s.Cancel(MaxioAuth.UserName(user), subscriptionId, ct)))
            .WithTags("MaxioEndpoints");
}

public class RestartSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId}/restart",
            [Authorize(AuthenticationSchemes = MaxioAuth.JWT)] async (int subscriptionId, ClaimsPrincipal user, MaxioService s, CancellationToken ct) =>
                Results.Ok(await s.Restart(MaxioAuth.UserName(user), subscriptionId, ct)))
            .WithTags("MaxioEndpoints");
}

public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = MaxioAuth.JWT)] async (int subscriptionId, SwitchPlanRequest r, ClaimsPrincipal user, MaxioService s, CancellationToken ct) =>
                Results.Ok(await s.Switch(MaxioAuth.UserName(user), subscriptionId, r.PlanHandle, ct)))
            .WithTags("MaxioEndpoints");
}

public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscriptions/{subscriptionId}/usage",
            [Authorize(AuthenticationSchemes = MaxioAuth.JWT)] async (int subscriptionId, string? date, ClaimsPrincipal user, MaxioService s, CancellationToken ct) =>
            {
                if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                    throw new MaxioException(400, "Query parameter 'date' is required in the form YYYY-MM-DD.");
                return Results.Ok(await s.Usage(MaxioAuth.UserName(user), subscriptionId, day, ct));
            })
            .WithTags("MaxioEndpoints");
}

public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (CreatePlanRequest r, MaxioService s, CancellationToken ct) =>
            {
                var plan = await s.CreatePlan(r.Name, r.MonthlyPriceInCents, r.BrandId, ct);
                return Results.Created($"api/plans/{plan.Handle}", plan);
            })
            .WithTags("MaxioEndpoints");
}

public class CurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (int planId, CurrencyPriceRequest r, MaxioService s, CancellationToken ct) =>
                Results.Created($"api/admin/plans/{planId}/currency-prices", await s.AddCurrencyPrice(planId, r.Currency, r.Price, ct)))
            .WithTags("MaxioEndpoints");
}

public class NextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (int subscriptionId, NextBillingDateRequest r, MaxioService s, CancellationToken ct) =>
            {
                if (!DateOnly.TryParseExact(r.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                    throw new MaxioException(400, "'date' is required in the form YYYY-MM-DD.");
                return Results.Ok(await s.SetNextBillingDate(subscriptionId, day, ct));
            })
            .WithTags("MaxioEndpoints");
}

using System;
using System.Globalization;
using System.Security.Claims;
using System.Threading;
using BlazorShared.Authorization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public record SubscribeRequest(string? PlanHandle);
public record SwitchPlanRequest(string? PlanHandle);
public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, string? Brand, int? BrandId);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? Date);

internal static class EndpointHelpers
{
    public const string Jwt = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>The shopper's identity always comes from the JWT, never from the request.</summary>
    public static string Shopper(ClaimsPrincipal user)
        => user.FindFirstValue(ClaimTypes.Name) ?? throw new MaxioApiException(401, "no identity in token");

    public static bool TryDate(string? text, out DateOnly date)
        => DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out date);
}

/// <summary>Lists the plans a shopper can subscribe to</summary>
public class PlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = EndpointHelpers.Jwt)] async (MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(await billing.ListPlans(ct)))
            .Produces<PlanListDto>().WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Subscribes the signed-in shopper to a plan</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = EndpointHelpers.Jwt)] async (SubscribeRequest request, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
            {
                var sub = await billing.Subscribe(EndpointHelpers.Shopper(user), request.PlanHandle, ct);
                return Results.Created($"api/subscriptions/{sub.Id}", sub);
            })
            .Produces<SubscriptionDto>(201).WithTags("SubscriptionEndpoints");
    }
}

/// <summary>One of the shopper's subscriptions, with whether it is paid</summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}",
            [Authorize(AuthenticationSchemes = EndpointHelpers.Jwt)] async (string subscriptionId, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(await billing.Get(EndpointHelpers.Shopper(user), SubscriptionId.Parse(subscriptionId), ct)))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Pause, resume, cancel, restart and switch a subscription</summary>
public class SubscriptionActionEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/pause",
            [Authorize(AuthenticationSchemes = EndpointHelpers.Jwt)] async (string subscriptionId, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(await billing.Pause(EndpointHelpers.Shopper(user), SubscriptionId.Parse(subscriptionId), ct)))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId}/resume",
            [Authorize(AuthenticationSchemes = EndpointHelpers.Jwt)] async (string subscriptionId, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(await billing.Resume(EndpointHelpers.Shopper(user), SubscriptionId.Parse(subscriptionId), ct)))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = EndpointHelpers.Jwt)] async (string subscriptionId, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(await billing.Cancel(EndpointHelpers.Shopper(user), SubscriptionId.Parse(subscriptionId), ct)))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId}/restart",
            [Authorize(AuthenticationSchemes = EndpointHelpers.Jwt)] async (string subscriptionId, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(await billing.Restart(EndpointHelpers.Shopper(user), SubscriptionId.Parse(subscriptionId), ct)))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = EndpointHelpers.Jwt)] async (string subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(await billing.Switch(EndpointHelpers.Shopper(user), SubscriptionId.Parse(subscriptionId), request.PlanHandle, ct)))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Metered usage of a subscription on a single day</summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}/usage",
            [Authorize(AuthenticationSchemes = EndpointHelpers.Jwt)] async (string subscriptionId, string? date, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
            {
                if (!EndpointHelpers.TryDate(date, out var day))
                    throw new MaxioApiException(400, "date is required, as YYYY-MM-DD");
                return Results.Ok(await billing.Usage(EndpointHelpers.Shopper(user), SubscriptionId.Parse(subscriptionId), day, ct));
            })
            .Produces<UsageDto>().WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Staff: plans, currency prices and next billing date</summary>
public class AdminBillingEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = EndpointHelpers.Jwt)] async (CreatePlanRequest request, MaxioBilling billing, CancellationToken ct) =>
            {
                var plan = await billing.CreatePlan(request.Name, request.MonthlyPrice, request.Brand, request.BrandId, ct);
                return Results.Created($"api/plans", plan);
            })
            .Produces<PlanDto>(201).WithTags("SubscriptionEndpoints");

        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = EndpointHelpers.Jwt)] async (string planId, CurrencyPriceRequest request, MaxioBilling billing, CancellationToken ct) =>
            {
                if (!int.TryParse(planId, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
                    throw new MaxioApiException(400, "planId must be a number");
                var cp = await billing.AddCurrencyPrice(id, request.Currency, request.Price, ct);
                return Results.Created($"api/admin/plans/{id}/currency-prices", cp);
            })
            .Produces<CurrencyPriceDto>(201).WithTags("SubscriptionEndpoints");

        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
            [Authorize(Roles = Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = EndpointHelpers.Jwt)] async (string subscriptionId, NextBillingDateRequest request, MaxioBilling billing, CancellationToken ct) =>
            {
                if (!EndpointHelpers.TryDate(request.Date, out var day))
                    throw new MaxioApiException(400, "date is required, as YYYY-MM-DD");
                return Results.Ok(await billing.SetNextBillingDate(SubscriptionId.Parse(subscriptionId), day, DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-1)), ct));
            })
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");
    }
}

internal static class SubscriptionId
{
    public static int Parse(string text)
        => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            ? id
            : throw new MaxioApiException(400, "subscriptionId must be a number");
}

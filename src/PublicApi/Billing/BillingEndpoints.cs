using System;
using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal static class BillingInput
{
    public const string SHOPPER = JwtBearerDefaults.AuthenticationScheme;
    public const string ADMIN_ROLE = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    /// <summary>The signed-in shopper, taken from the JWT only.</summary>
    public static string? Identity(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.Name) is { Length: > 0 } name ? name : null;

    public static IResult BadRequest(string message) =>
        Results.Json(new BlazorShared.Models.ErrorDetails { StatusCode = 400, Message = message }, statusCode: 400);

    public static IResult Unauthorized() =>
        Results.Json(new BlazorShared.Models.ErrorDetails { StatusCode = 401, Message = "The token carries no user." }, statusCode: 401);

    public static bool TryDate(string? text, out DateTime date) =>
        DateTime.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
}

/// <summary>Lists the plans the shop offers.</summary>
public class PlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
                [Authorize(AuthenticationSchemes = BillingInput.SHOPPER)] async (BillingService billing, CancellationToken ct) =>
                    Results.Ok(await billing.ListPlansAsync(ct)))
            .Produces<PlanListResponse>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Subscribes the signed-in shopper to a plan.</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
                [Authorize(AuthenticationSchemes = BillingInput.SHOPPER)] async (SubscribeBody? body, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                {
                    var identity = BillingInput.Identity(user);
                    if (identity == null) return BillingInput.Unauthorized();
                    var handle = body?.Handle?.Trim();
                    var alt = body?.PlanHandle?.Trim();
                    if (string.IsNullOrEmpty(handle)) handle = alt;
                    else if (!string.IsNullOrEmpty(alt) && !string.Equals(handle, alt, StringComparison.Ordinal))
                        return BillingInput.BadRequest("handle and planHandle disagree.");
                    if (string.IsNullOrEmpty(handle)) return BillingInput.BadRequest("handle is required.");
                    var sub = await billing.SubscribeAsync(identity, handle, ct);
                    return Results.Created($"api/subscriptions/{sub.Id}", sub);
                })
            .Produces<SubscriptionDto>(201)
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Shows one of the shopper's subscriptions.</summary>
public class SubscriptionGetEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}",
                [Authorize(AuthenticationSchemes = BillingInput.SHOPPER)] async (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                {
                    var identity = BillingInput.Identity(user);
                    if (identity == null) return BillingInput.Unauthorized();
                    return Results.Ok(await billing.GetSubscriptionAsync(identity, subscriptionId, ct));
                })
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Pause, resume, cancel and restart a subscription.</summary>
public class SubscriptionStatusEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
                [Authorize(AuthenticationSchemes = BillingInput.SHOPPER)] async (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                    BillingInput.Identity(user) is { } who ? Results.Ok(await billing.PauseAsync(who, subscriptionId, ct)) : BillingInput.Unauthorized())
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
                [Authorize(AuthenticationSchemes = BillingInput.SHOPPER)] async (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                    BillingInput.Identity(user) is { } who ? Results.Ok(await billing.ResumeAsync(who, subscriptionId, ct)) : BillingInput.Unauthorized())
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
                [Authorize(AuthenticationSchemes = BillingInput.SHOPPER)] async (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                    BillingInput.Identity(user) is { } who ? Results.Ok(await billing.CancelAsync(who, subscriptionId, ct)) : BillingInput.Unauthorized())
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
                [Authorize(AuthenticationSchemes = BillingInput.SHOPPER)] async (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                    BillingInput.Identity(user) is { } who ? Results.Ok(await billing.RestartAsync(who, subscriptionId, ct)) : BillingInput.Unauthorized())
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

/// <summary>Switches a subscription to another plan.</summary>
public class SubscriptionSwitchEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
                [Authorize(AuthenticationSchemes = BillingInput.SHOPPER)] async (int subscriptionId, SubscribeBody? body, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                {
                    var identity = BillingInput.Identity(user);
                    if (identity == null) return BillingInput.Unauthorized();
                    var handle = body?.Handle?.Trim();
                    var alt = body?.PlanHandle?.Trim();
                    if (string.IsNullOrEmpty(handle)) handle = alt;
                    else if (!string.IsNullOrEmpty(alt) && !string.Equals(handle, alt, StringComparison.Ordinal))
                        return BillingInput.BadRequest("handle and planHandle disagree.");
                    if (string.IsNullOrEmpty(handle)) return BillingInput.BadRequest("handle is required.");
                    return Results.Ok(await billing.SwitchAsync(identity, subscriptionId, handle, ct));
                })
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Metered usage on one day.</summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
                [Authorize(AuthenticationSchemes = BillingInput.SHOPPER)] async (int subscriptionId, string? date, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                {
                    var identity = BillingInput.Identity(user);
                    if (identity == null) return BillingInput.Unauthorized();
                    if (!BillingInput.TryDate(date, out var day))
                        return BillingInput.BadRequest("date is required, as YYYY-MM-DD.");
                    return Results.Ok(await billing.UsageAsync(identity, subscriptionId, day, ct));
                })
            .Produces<UsageDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Staff adds a plan.</summary>
public class AdminCreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
                [Authorize(Roles = BillingInput.ADMIN_ROLE, AuthenticationSchemes = BillingInput.SHOPPER)] async (CreatePlanBody? body, BillingService billing, CancellationToken ct) =>
                {
                    if (string.IsNullOrWhiteSpace(body?.Name)) return BillingInput.BadRequest("name is required.");
                    if (body.Price == null) return BillingInput.BadRequest("price is required.");
                    if (body.Brand is not { } brandElement) return BillingInput.BadRequest("brand is required.");
                    string? brand = brandElement.ValueKind switch
                    {
                        JsonValueKind.String => brandElement.GetString(),
                        JsonValueKind.Number => null,
                        _ => null,
                    };
                    if (brandElement.ValueKind == JsonValueKind.Number)
                    {
                        if (!brandElement.TryGetInt32(out var brandId)) return BillingInput.BadRequest("brand must be a brand name or id.");
                        var found = await billing.BrandNameByIdAsync(brandId, ct);
                        if (found == null) return BillingInput.BadRequest($"Brand {brandId} is not in the shop's catalog.");
                        brand = found;
                    }
                    if (string.IsNullOrWhiteSpace(brand)) return BillingInput.BadRequest("brand must be a brand name or id.");
                    var plan = await billing.CreatePlanAsync(body.Name, body.Price.Value, brand, ct);
                    return Results.Created($"api/plans", plan);
                })
            .Produces<PlanDto>(201)
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Staff prices a plan in another currency.</summary>
public class AdminCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
                [Authorize(Roles = BillingInput.ADMIN_ROLE, AuthenticationSchemes = BillingInput.SHOPPER)] async (int planId, CurrencyPriceBody? body, BillingService billing, CancellationToken ct) =>
                {
                    var currency = body?.Currency?.Trim();
                    if (string.IsNullOrEmpty(currency) || currency.Length != 3 || !char.IsLetter(currency[0]) || !char.IsLetter(currency[1]) || !char.IsLetter(currency[2]))
                        return BillingInput.BadRequest("currency is required, as a 3-letter code.");
                    if (body!.Price == null || body.Price <= 0) return BillingInput.BadRequest("price is required and must be greater than zero.");
                    return Results.Ok(await billing.SetCurrencyPriceAsync(planId, currency, body.Price.Value, ct));
                })
            .Produces<CurrencyPriceDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Staff sets the date a subscriber is next billed.</summary>
public class AdminNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
                [Authorize(Roles = BillingInput.ADMIN_ROLE, AuthenticationSchemes = BillingInput.SHOPPER)] async (int subscriptionId, NextBillingDateBody? body, BillingService billing, CancellationToken ct) =>
                {
                    if (!BillingInput.TryDate(body?.Date, out var date))
                        return BillingInput.BadRequest("date is required, as YYYY-MM-DD.");
                    return Results.Ok(await billing.SetNextBillingDateAsync(subscriptionId, date, ct));
                })
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

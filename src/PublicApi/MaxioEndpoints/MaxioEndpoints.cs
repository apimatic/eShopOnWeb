using System;
using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.MaxioEndpoints;

internal static class EndpointHelpers
{
    public const string SHOPPER = JwtBearerDefaults.AuthenticationScheme;
    public const string ADMIN = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    /// <summary>The caller's identity always comes from the JWT.</summary>
    public static string User(ClaimsPrincipal principal) =>
        principal.FindFirst(ClaimTypes.Name)?.Value is { Length: > 0 } n
            ? n
            : throw new MaxioApiException(StatusCodes.Status401Unauthorized, "The caller's identity is missing from the token.");

    public static DateOnly ParseDate(string? text, string what)
    {
        if (string.IsNullOrWhiteSpace(text)) throw MaxioApiException.BadRequest($"{what} is required (YYYY-MM-DD).");
        var t = text.Trim();
        if (t.Length >= 10) t = t[..10];
        if (!DateOnly.TryParseExact(t, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            throw MaxioApiException.BadRequest($"{what} must be a real date in the form YYYY-MM-DD.");
        return d;
    }
}

/// <summary>Feature 1: list the plans a shopper can subscribe to.</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = EndpointHelpers.SHOPPER)] async
            (MaxioBillingService billing, HttpContext http) =>
            {
                var plans = await billing.Bounded(ct => billing.ListPlans(ct), http.RequestAborted);
                return Results.Ok(new ListPlansResponse { Plans = new(plans) });
            })
            .Produces<ListPlansResponse>()
            .WithTags("MaxioEndpoints");
    }
}

/// <summary>Feature 2: subscribe to a plan.</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = EndpointHelpers.SHOPPER)] async
            (PlanHandleRequest request, ClaimsPrincipal user, MaxioBillingService billing, HttpContext http) =>
            {
                var name = EndpointHelpers.User(user);
                var sub = await billing.Bounded(ct => billing.Subscribe(name, request.Resolve(), ct), http.RequestAborted);
                return Results.Created($"api/subscriptions/{sub.SubscriptionId}", sub);
            })
            .Produces<SubscriptionDto>(StatusCodes.Status201Created)
            .WithTags("MaxioEndpoints");
    }
}

/// <summary>Features 3-7: one subscription, its state changes and its usage.</summary>
public class SubscriptionEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = EndpointHelpers.SHOPPER)] async
            (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, HttpContext http) =>
            {
                var name = EndpointHelpers.User(user);
                return Results.Ok(await billing.Bounded(ct => billing.GetSubscription(name, subscriptionId, ct), http.RequestAborted));
            }).Produces<SubscriptionDto>().WithTags("MaxioEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = EndpointHelpers.SHOPPER)] async
            (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, HttpContext http) =>
            {
                var name = EndpointHelpers.User(user);
                return Results.Ok(await billing.Bounded(ct => billing.Pause(name, subscriptionId, ct), http.RequestAborted));
            }).Produces<SubscriptionDto>().WithTags("MaxioEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = EndpointHelpers.SHOPPER)] async
            (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, HttpContext http) =>
            {
                var name = EndpointHelpers.User(user);
                return Results.Ok(await billing.Bounded(ct => billing.Resume(name, subscriptionId, ct), http.RequestAborted));
            }).Produces<SubscriptionDto>().WithTags("MaxioEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = EndpointHelpers.SHOPPER)] async
            (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, HttpContext http) =>
            {
                var name = EndpointHelpers.User(user);
                return Results.Ok(await billing.Bounded(ct => billing.Cancel(name, subscriptionId, ct), http.RequestAborted));
            }).Produces<SubscriptionDto>().WithTags("MaxioEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = EndpointHelpers.SHOPPER)] async
            (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, HttpContext http) =>
            {
                var name = EndpointHelpers.User(user);
                return Results.Ok(await billing.Bounded(ct => billing.Restart(name, subscriptionId, ct), http.RequestAborted));
            }).Produces<SubscriptionDto>().WithTags("MaxioEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = EndpointHelpers.SHOPPER)] async
            (int subscriptionId, PlanHandleRequest request, ClaimsPrincipal user, MaxioBillingService billing, HttpContext http) =>
            {
                var name = EndpointHelpers.User(user);
                return Results.Ok(await billing.Bounded(ct => billing.Switch(name, subscriptionId, request.Resolve(), ct), http.RequestAborted));
            }).Produces<SubscriptionDto>().WithTags("MaxioEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = EndpointHelpers.SHOPPER)] async
            (int subscriptionId, string? date, ClaimsPrincipal user, MaxioBillingService billing, HttpContext http) =>
            {
                var name = EndpointHelpers.User(user);
                var day = EndpointHelpers.ParseDate(date, "date");
                return Results.Ok(await billing.Bounded(ct => billing.Usage(name, subscriptionId, day, ct), http.RequestAborted));
            }).Produces<UsageDayDto>().WithTags("MaxioEndpoints");
    }
}

/// <summary>Features 8-10: staff endpoints.</summary>
public class MaxioAdminEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = EndpointHelpers.ADMIN, AuthenticationSchemes = EndpointHelpers.SHOPPER)] async
            (CreatePlanRequest request, MaxioBillingService billing, HttpContext http) =>
            {
                var plan = await billing.Bounded(ct => billing.CreatePlan(request.Name, request.MonthlyPrice ?? request.Price,
                    request.Brand, request.BrandId ?? request.CatalogBrandId, ct), http.RequestAborted);
                return Results.Created("api/plans", plan);
            }).Produces<PlanDto>(StatusCodes.Status201Created).WithTags("MaxioEndpoints");

        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = EndpointHelpers.ADMIN, AuthenticationSchemes = EndpointHelpers.SHOPPER)] async
            (int planId, CurrencyPriceRequest request, MaxioBillingService billing, HttpContext http) =>
            {
                var result = await billing.Bounded(ct => billing.AddCurrencyPrice(planId, request.Currency, request.Price, ct), http.RequestAborted);
                return Results.Ok(result);
            }).Produces<CurrencyPriceDto>().WithTags("MaxioEndpoints");

        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = EndpointHelpers.ADMIN, AuthenticationSchemes = EndpointHelpers.SHOPPER)] async
            (int subscriptionId, NextBillingDateRequest request, MaxioBillingService billing, HttpContext http) =>
            {
                var date = EndpointHelpers.ParseDate(request.Date ?? request.NextBillingDate, "date");
                return Results.Ok(await billing.Bounded(ct => billing.SetNextBillingDate(subscriptionId, date, ct), http.RequestAborted));
            }).Produces<SubscriptionDto>().WithTags("MaxioEndpoints");
    }
}

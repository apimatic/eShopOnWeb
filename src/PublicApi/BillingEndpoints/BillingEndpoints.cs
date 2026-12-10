using System;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public record SubscribeRequest(string? PlanHandle);
public record SwitchPlanRequest(string? PlanHandle);
public record CancelSubscriptionRequest(bool AtEndOfPeriod = false);
public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, string? Brand);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? Date);

internal static class Billing
{
    public const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>The caller's identity is the name claim of the JWT.</summary>
    public static string Caller(ClaimsPrincipal user) =>
        user.FindFirst(ClaimTypes.Name)?.Value is { Length: > 0 } n ? n : throw new BillingException(401, "The token carries no user name.");

    public static int Id(string raw, string what) =>
        int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : throw new BillingException(400, $"{what} must be a number.");

    public static DateOnly Date(string? raw, string what) =>
        DateOnly.TryParseExact(raw, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : throw new BillingException(400, $"{what} must be a date in the form YYYY-MM-DD.");
}

/// <summary>Plans a shopper can subscribe to</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/plans", [Authorize(AuthenticationSchemes = Billing.Scheme)] async (MaxioGateway g, CancellationToken ct) =>
            Results.Ok(await g.ListPlans(ct))).Produces<PlanListDto>().WithTags("BillingEndpoints");
}

public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions", [Authorize(AuthenticationSchemes = Billing.Scheme)] async (SubscribeRequest request, ClaimsPrincipal user, MaxioGateway g, CancellationToken ct) =>
        {
            var sub = await g.Subscribe(Billing.Caller(user), request.PlanHandle, ct);
            return Results.Json(sub, statusCode: StatusCodes.Status201Created);
        }).Produces<SubscriptionDto>(201).WithTags("BillingEndpoints");
}

public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscriptions/{subscriptionId}", [Authorize(AuthenticationSchemes = Billing.Scheme)] async (string subscriptionId, ClaimsPrincipal user, MaxioGateway g, CancellationToken ct) =>
            Results.Ok(await g.Get(Billing.Caller(user), Billing.Id(subscriptionId, "subscriptionId"), ct))).Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

public class SubscriptionStatusEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/pause", [Authorize(AuthenticationSchemes = Billing.Scheme)] async (string subscriptionId, ClaimsPrincipal user, MaxioGateway g, CancellationToken ct) =>
            Results.Ok(await g.Pause(Billing.Caller(user), Billing.Id(subscriptionId, "subscriptionId"), ct))).Produces<SubscriptionDto>().WithTags("BillingEndpoints");
        app.MapPost("api/subscriptions/{subscriptionId}/resume", [Authorize(AuthenticationSchemes = Billing.Scheme)] async (string subscriptionId, ClaimsPrincipal user, MaxioGateway g, CancellationToken ct) =>
            Results.Ok(await g.Resume(Billing.Caller(user), Billing.Id(subscriptionId, "subscriptionId"), ct))).Produces<SubscriptionDto>().WithTags("BillingEndpoints");
        app.MapPost("api/subscriptions/{subscriptionId}/cancel", [Authorize(AuthenticationSchemes = Billing.Scheme)] async (string subscriptionId, CancelSubscriptionRequest? request, ClaimsPrincipal user, MaxioGateway g, CancellationToken ct) =>
            Results.Ok(await g.Cancel(Billing.Caller(user), Billing.Id(subscriptionId, "subscriptionId"), request?.AtEndOfPeriod ?? false, ct))).Produces<SubscriptionDto>().WithTags("BillingEndpoints");
        app.MapPost("api/subscriptions/{subscriptionId}/restart", [Authorize(AuthenticationSchemes = Billing.Scheme)] async (string subscriptionId, ClaimsPrincipal user, MaxioGateway g, CancellationToken ct) =>
            Results.Ok(await g.Restart(Billing.Caller(user), Billing.Id(subscriptionId, "subscriptionId"), ct))).Produces<SubscriptionDto>().WithTags("BillingEndpoints");
        app.MapPost("api/subscriptions/{subscriptionId}/switch", [Authorize(AuthenticationSchemes = Billing.Scheme)] async (string subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, MaxioGateway g, CancellationToken ct) =>
            Results.Ok(await g.Switch(Billing.Caller(user), Billing.Id(subscriptionId, "subscriptionId"), request.PlanHandle, ct))).Produces<SubscriptionDto>().WithTags("BillingEndpoints");
        app.MapGet("api/subscriptions/{subscriptionId}/usage", [Authorize(AuthenticationSchemes = Billing.Scheme)] async (string subscriptionId, string? date, ClaimsPrincipal user, MaxioGateway g, CancellationToken ct) =>
            Results.Ok(await g.Usage(Billing.Caller(user), Billing.Id(subscriptionId, "subscriptionId"), Billing.Date(date, "date"), ct))).Produces<UsageDto>().WithTags("BillingEndpoints");
    }
}

public class AdminBillingEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans", [Authorize(Roles = Billing.Admin, AuthenticationSchemes = Billing.Scheme)] async (CreatePlanRequest request, IRepository<CatalogBrand> brands, MaxioGateway g, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(request.Name)) throw new BillingException(400, "name is required.");
            if (request.MonthlyPrice is null) throw new BillingException(400, "monthlyPrice is required.");
            if (request.MonthlyPrice < 0 || decimal.Round(request.MonthlyPrice.Value, 2) != request.MonthlyPrice)
                throw new BillingException(422, "monthlyPrice must not be negative and may have at most 2 decimals.");
            if (string.IsNullOrWhiteSpace(request.Brand)) throw new BillingException(400, "brand is required.");
            var all = await brands.ListAsync(ct);
            var brand = all.FirstOrDefault(b => string.Equals(b.Brand, request.Brand.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? throw new BillingException(422, $"'{request.Brand}' is not a brand in the catalog. Valid brands: {string.Join(", ", all.Select(b => b.Brand))}.");
            var plan = await g.CreatePlan(request.Name.Trim(), request.MonthlyPrice.Value, brand.Id, brand.Brand, ct);
            return Results.Json(plan, statusCode: StatusCodes.Status201Created);
        }).Produces<PlanDto>(201).WithTags("BillingEndpoints");

        app.MapPost("api/admin/plans/{planId}/currency-prices", [Authorize(Roles = Billing.Admin, AuthenticationSchemes = Billing.Scheme)] async (string planId, CurrencyPriceRequest request, MaxioGateway g, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(request.Currency)) throw new BillingException(400, "currency is required.");
            if (request.Price is null || request.Price < 0) throw new BillingException(400, "price is required and must not be negative.");
            return Results.Ok(await g.SetCurrencyPrice(Billing.Id(planId, "planId"), request.Currency, request.Price.Value, ct));
        }).Produces<CurrencyPriceDto>().WithTags("BillingEndpoints");

        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date", [Authorize(Roles = Billing.Admin, AuthenticationSchemes = Billing.Scheme)] async (string subscriptionId, NextBillingDateRequest request, MaxioGateway g, CancellationToken ct) =>
            Results.Ok(await g.SetNextBillingDate(Billing.Id(subscriptionId, "subscriptionId"), Billing.Date(request.Date, "date"), ct))).Produces<BillingDateDto>().WithTags("BillingEndpoints");
    }
}

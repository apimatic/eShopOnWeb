using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public record SubscribeRequest(string? PlanHandle);
public record SwitchPlanRequest(string? PlanHandle);
public record AddPlanRequest(string? Name, decimal? MonthlyPrice, int? CatalogBrandId);
public record AddCurrencyPriceRequest(string? Currency, decimal? Price);
public record SetNextBillingDateRequest(string? Date);

internal static class Caller
{
    public const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    /// <summary>The caller identity always comes from the JWT, never from the request.</summary>
    public static string Buyer(ClaimsPrincipal user) =>
        user.Identity?.Name ?? throw new MaxioOperationException(401, "Sign in to use subscriptions.");
}

/// <summary>Lists the plans a shopper can subscribe to.</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.ListPlans(Caller.Buyer(user), ct)))
            .WithTags("BillingEndpoints");
}

/// <summary>Subscribes the signed-in shopper to a plan.</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (SubscribeRequest request, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                Results.Json(await billing.Subscribe(Caller.Buyer(user), request.PlanHandle, ct), statusCode: StatusCodes.Status201Created))
            .WithTags("BillingEndpoints");
}

/// <summary>Shows one of the caller subscriptions, with whether anything is still owed.</summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.GetSubscription(Caller.Buyer(user), subscriptionId, ct)))
            .WithTags("BillingEndpoints");
}

public class PauseSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.Pause(Caller.Buyer(user), subscriptionId, ct)))
            .WithTags("BillingEndpoints");
}

public class ResumeSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.Resume(Caller.Buyer(user), subscriptionId, ct)))
            .WithTags("BillingEndpoints");
}

public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.Cancel(Caller.Buyer(user), subscriptionId, ct)))
            .WithTags("BillingEndpoints");
}

public class RestartSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.Restart(Caller.Buyer(user), subscriptionId, ct)))
            .WithTags("BillingEndpoints");
}

public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.Switch(Caller.Buyer(user), subscriptionId, request.PlanHandle, ct)))
            .WithTags("BillingEndpoints");
}

public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (int subscriptionId, string? date, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.UsageForDay(Caller.Buyer(user), subscriptionId, date, ct)))
            .WithTags("BillingEndpoints");
}

/// <summary>Staff: add a plan to a catalog brand.</summary>
public class AddPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/admin/plans",
            [Authorize(Roles = Caller.Admins, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (AddPlanRequest request, BillingService billing, CancellationToken ct) =>
                Results.Json(await billing.AddPlan(request.Name, request.MonthlyPrice, request.CatalogBrandId, ct), statusCode: StatusCodes.Status201Created))
            .WithTags("BillingEndpoints");
}

/// <summary>Staff: price a plan in another currency.</summary>
public class AddCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = Caller.Admins, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (int planId, AddCurrencyPriceRequest request, BillingService billing, CancellationToken ct) =>
                Results.Json(await billing.AddCurrencyPrice(planId, request.Currency, request.Price, ct), statusCode: StatusCodes.Status201Created))
            .WithTags("BillingEndpoints");
}

/// <summary>Staff: set the date a subscriber is next billed.</summary>
public class SetNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = Caller.Admins, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (int subscriptionId, SetNextBillingDateRequest request, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.SetNextBillingDate(subscriptionId, request.Date, ct)))
            .WithTags("BillingEndpoints");
}

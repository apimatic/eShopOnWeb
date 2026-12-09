using System;
using System.Globalization;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

internal static class BillingHttp
{
    /// <summary>The caller is whoever the JWT says: ClaimTypes.Name, as issued by IdentityTokenClaimService.</summary>
    public static string Caller(ClaimsPrincipal user)
    {
        var name = user.Identity?.Name ?? user.FindFirst(ClaimTypes.Name)?.Value;
        if (string.IsNullOrWhiteSpace(name))
            throw new BillingException(401, "The token does not identify a user.");
        return name;
    }
}

/// <summary>GET /api/plans: the plans a shopper can subscribe to.</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (MaxioBillingService billing, HttpContext http) =>
                Results.Ok(await billing.ListPlans(http.RequestAborted)))
            .Produces<ListPlansResponse>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>POST /api/subscriptions: subscribe the caller to a plan, no card details.</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (SubscribeRequest request, ClaimsPrincipal user, MaxioBillingService billing, HttpContext http) =>
            {
                var sub = await billing.Subscribe(BillingHttp.Caller(user), request.PlanHandle, http.RequestAborted);
                return Results.Created($"api/subscriptions/{sub.SubscriptionId}",
                    new SubscriptionDetailsResponse(request.CorrelationId()) { Subscription = sub });
            })
            .Produces<SubscriptionDetailsResponse>(StatusCodes.Status201Created)
            .WithTags("BillingEndpoints");
    }
}

/// <summary>GET /api/subscriptions/{subscriptionId}: one of the caller's subscriptions, with paid.</summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, HttpContext http) =>
                Results.Ok(new SubscriptionDetailsResponse
                {
                    Subscription = await billing.GetSubscription(BillingHttp.Caller(user), subscriptionId, http.RequestAborted)
                }))
            .Produces<SubscriptionDetailsResponse>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>POST /api/subscriptions/{id}/pause and /resume.</summary>
public class PauseResumeSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/pause",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, HttpContext http) =>
                Results.Ok(new SubscriptionDetailsResponse
                {
                    Subscription = await billing.Pause(BillingHttp.Caller(user), subscriptionId, http.RequestAborted)
                }))
            .Produces<SubscriptionDetailsResponse>()
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId}/resume",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, HttpContext http) =>
                Results.Ok(new SubscriptionDetailsResponse
                {
                    Subscription = await billing.Resume(BillingHttp.Caller(user), subscriptionId, http.RequestAborted)
                }))
            .Produces<SubscriptionDetailsResponse>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>POST /api/subscriptions/{id}/cancel and /restart.</summary>
public class CancelRestartSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, HttpContext http) =>
                Results.Ok(new SubscriptionDetailsResponse
                {
                    Subscription = await billing.Cancel(BillingHttp.Caller(user), subscriptionId, http.RequestAborted)
                }))
            .Produces<SubscriptionDetailsResponse>()
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId}/restart",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, HttpContext http) =>
                Results.Ok(new SubscriptionDetailsResponse
                {
                    Subscription = await billing.Restart(BillingHttp.Caller(user), subscriptionId, http.RequestAborted)
                }))
            .Produces<SubscriptionDetailsResponse>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>POST /api/subscriptions/{id}/switch: move the subscription to another plan.</summary>
public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, MaxioBillingService billing, HttpContext http) =>
                Results.Ok(new SubscriptionDetailsResponse(request.CorrelationId())
                {
                    Subscription = await billing.Switch(BillingHttp.Caller(user), subscriptionId, request.PlanHandle, http.RequestAborted)
                }))
            .Produces<SubscriptionDetailsResponse>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>GET /api/subscriptions/{id}/usage?date=YYYY-MM-DD: metered usage on one day.</summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}/usage",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (int subscriptionId, string? date, ClaimsPrincipal user, MaxioBillingService billing, HttpContext http) =>
            {
                if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                    throw new BillingException(400, "date is required in the form YYYY-MM-DD.");
                return Results.Ok(await billing.UsageForDay(BillingHttp.Caller(user), subscriptionId, day, http.RequestAborted));
            })
            .Produces<UsageDayResponse>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>POST /api/admin/plans: staff add a plan for a catalog brand.</summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (CreatePlanRequest request, MaxioBillingService billing, HttpContext http) =>
            {
                var plan = await billing.CreatePlan(request.Name, request.MonthlyPrice, request.Brand, http.RequestAborted);
                return Results.Created($"api/plans", new PlanResponse(request.CorrelationId()) { Plan = plan });
            })
            .Produces<PlanResponse>(StatusCodes.Status201Created)
            .WithTags("BillingEndpoints");
    }
}

/// <summary>POST /api/admin/plans/{planId}/currency-prices: staff price a plan in another currency.</summary>
public class CreateCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (int planId, CurrencyPriceRequest request, MaxioBillingService billing, HttpContext http) =>
            {
                var r = await billing.SetCurrencyPrice(planId, request.Currency, request.Price, http.RequestAborted);
                return Results.Ok(new CurrencyPriceResponse(request.CorrelationId())
                {
                    PlanId = r.PlanId, Currency = r.Currency, Price = r.Price
                });
            })
            .Produces<CurrencyPriceResponse>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>PUT /api/admin/subscriptions/{id}/next-billing-date: staff set when a subscriber is next billed.</summary>
public class SetNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (int subscriptionId, NextBillingDateRequest request, MaxioBillingService billing, HttpContext http) =>
                Results.Ok(new SubscriptionDetailsResponse(request.CorrelationId())
                {
                    Subscription = await billing.SetNextBillingDate(subscriptionId, request.Date, http.RequestAborted)
                }))
            .Produces<SubscriptionDetailsResponse>()
            .WithTags("BillingEndpoints");
    }
}

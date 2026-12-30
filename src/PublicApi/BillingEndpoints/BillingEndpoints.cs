using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

// Shoppers: the caller is whoever the JWT says (ClaimTypes.Name). Staff: the Administrators role.

/// <summary>Lists the plans a shopper can subscribe to</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                    (MaxioBillingService billing, CancellationToken ct) =>
                    Results.Ok(new ListPlansResponse(await billing.ListPlans(ct))))
            .Produces<ListPlansResponse>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Subscribes the signed-in shopper to a plan</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                    (SubscribeRequest request, HttpContext http, MaxioBillingService billing, CancellationToken ct) =>
                    Results.Ok(await billing.Subscribe(http.User.Identity?.Name, request?.PlanHandle, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Shows one of the shopper's subscriptions</summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                    (int subscriptionId, HttpContext http, MaxioBillingService billing, CancellationToken ct) =>
                    Results.Ok(await billing.GetSubscription(http.User.Identity?.Name, subscriptionId, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Pauses and resumes a subscription</summary>
public class PauseResumeSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/pause",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                    (int subscriptionId, HttpContext http, MaxioBillingService billing, CancellationToken ct) =>
                    Results.Ok(await billing.Pause(http.User.Identity?.Name, subscriptionId, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId}/resume",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                    (int subscriptionId, HttpContext http, MaxioBillingService billing, CancellationToken ct) =>
                    Results.Ok(await billing.Resume(http.User.Identity?.Name, subscriptionId, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Cancels and restarts a subscription</summary>
public class CancelRestartSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                    (int subscriptionId, HttpContext http, MaxioBillingService billing, CancellationToken ct) =>
                    Results.Ok(await billing.Cancel(http.User.Identity?.Name, subscriptionId, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId}/restart",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                    (int subscriptionId, HttpContext http, MaxioBillingService billing, CancellationToken ct) =>
                    Results.Ok(await billing.Restart(http.User.Identity?.Name, subscriptionId, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Switches a subscription to another plan</summary>
public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                    (int subscriptionId, SwitchPlanRequest request, HttpContext http, MaxioBillingService billing,
                        CancellationToken ct) =>
                    Results.Ok(await billing.SwitchPlan(http.User.Identity?.Name, subscriptionId, request?.PlanHandle, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Metered usage of a subscription on one day</summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}/usage",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                    (int subscriptionId, string? date, HttpContext http, MaxioBillingService billing, CancellationToken ct) =>
                    Results.Ok(await billing.GetUsage(http.User.Identity?.Name, subscriptionId, date, ct)))
            .Produces<UsageResponse>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Staff: adds a plan</summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
                [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                    (CreatePlanRequest request, MaxioBillingService billing, CancellationToken ct) =>
                    Results.Ok(await billing.CreatePlan(request?.Name, request?.MonthlyPrice, request?.Brand, ct)))
            .Produces<PlanDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Staff: prices a plan in another currency</summary>
public class AddCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId}/currency-prices",
                [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                    (int planId, CurrencyPriceRequest request, MaxioBillingService billing, CancellationToken ct) =>
                    Results.Ok(await billing.AddCurrencyPrice(planId, request?.Currency, request?.Price, ct)))
            .Produces<CurrencyPriceDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Staff: sets the date a subscriber is next billed</summary>
public class SetNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
                [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                    (int subscriptionId, NextBillingDateRequest request, MaxioBillingService billing, CancellationToken ct) =>
                    Results.Ok(await billing.SetNextBillingDate(subscriptionId, request?.Date, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

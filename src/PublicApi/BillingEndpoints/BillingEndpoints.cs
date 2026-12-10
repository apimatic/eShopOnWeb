using System;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

// Request bodies. The caller's identity and role always come from the JWT, never from the body.
public record SubscribeRequest(string? PlanHandle);
public record SwitchPlanRequest(string? PlanHandle);
public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, int? BrandId);
public record AddCurrencyPriceRequest(string? Currency, decimal? Price);
public record SetNextBillingDateRequest(DateOnly? Date);

internal static class BillingAuth
{
    public const string ADMIN = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    public const string SCHEME = JwtBearerDefaults.AuthenticationScheme;
}

/// <summary>List the plans a shopper can subscribe to</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = BillingAuth.SCHEME)]
            (HttpContext http, BillingService billing) => billing.ListPlans(http))
            .Produces<ListPlansResponse>().WithTags("BillingEndpoints");
    }
}

/// <summary>Subscribe the signed-in shopper to a plan</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = BillingAuth.SCHEME)]
            (SubscribeRequest request, HttpContext http, BillingService billing) => billing.Subscribe(http, request.PlanHandle))
            .Produces<SubscriptionSummaryDto>(StatusCodes.Status201Created).WithTags("BillingEndpoints");
    }
}

/// <summary>Show one of the shopper's subscriptions</summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = BillingAuth.SCHEME)]
            (int subscriptionId, HttpContext http, BillingService billing) => billing.GetSubscription(http, subscriptionId))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

/// <summary>Pause a subscription</summary>
public class PauseSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = BillingAuth.SCHEME)]
            (int subscriptionId, HttpContext http, BillingService billing) => billing.Pause(http, subscriptionId))
            .Produces<SubscriptionSummaryDto>().WithTags("BillingEndpoints");
    }
}

/// <summary>Resume a paused subscription</summary>
public class ResumeSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = BillingAuth.SCHEME)]
            (int subscriptionId, HttpContext http, BillingService billing) => billing.Resume(http, subscriptionId))
            .Produces<SubscriptionSummaryDto>().WithTags("BillingEndpoints");
    }
}

/// <summary>Cancel a subscription</summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = BillingAuth.SCHEME)]
            (int subscriptionId, HttpContext http, BillingService billing) => billing.Cancel(http, subscriptionId))
            .Produces<SubscriptionSummaryDto>().WithTags("BillingEndpoints");
    }
}

/// <summary>Restart a cancelled subscription</summary>
public class RestartSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = BillingAuth.SCHEME)]
            (int subscriptionId, HttpContext http, BillingService billing) => billing.Restart(http, subscriptionId))
            .Produces<SubscriptionSummaryDto>().WithTags("BillingEndpoints");
    }
}

/// <summary>Switch a subscription to another plan</summary>
public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = BillingAuth.SCHEME)]
            (int subscriptionId, SwitchPlanRequest request, HttpContext http, BillingService billing) =>
                billing.Switch(http, subscriptionId, request.PlanHandle))
            .Produces<SubscriptionSummaryDto>().WithTags("BillingEndpoints");
    }
}

/// <summary>Metered usage of a subscription on one day</summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = BillingAuth.SCHEME)]
            (int subscriptionId, string? date, HttpContext http, BillingService billing) =>
                billing.UsageForDay(http, subscriptionId, date))
            .Produces<UsageForDayResponse>().WithTags("BillingEndpoints");
    }
}

/// <summary>Staff: add a plan</summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BillingAuth.ADMIN, AuthenticationSchemes = BillingAuth.SCHEME)]
            (CreatePlanRequest request, HttpContext http, BillingService billing) =>
                billing.CreatePlan(http, request.Name, request.MonthlyPrice, request.BrandId))
            .Produces<PlanDto>(StatusCodes.Status201Created).WithTags("BillingEndpoints");
    }
}

/// <summary>Staff: price a plan in another currency</summary>
public class AddCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = BillingAuth.ADMIN, AuthenticationSchemes = BillingAuth.SCHEME)]
            (int planId, AddCurrencyPriceRequest request, HttpContext http, BillingService billing) =>
                billing.AddCurrencyPrice(http, planId, request.Currency, request.Price))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Staff: set the date a subscriber is next billed</summary>
public class SetNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = BillingAuth.ADMIN, AuthenticationSchemes = BillingAuth.SCHEME)]
            (int subscriptionId, SetNextBillingDateRequest request, HttpContext http, BillingService billing) =>
                billing.SetNextBillingDate(http, subscriptionId, request.Date))
            .Produces<SubscriptionSummaryDto>().WithTags("BillingEndpoints");
    }
}

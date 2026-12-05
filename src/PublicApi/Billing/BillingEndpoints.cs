using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Shopper-facing subscription endpoints. The caller is the JWT's name; a shopper reaches only their own subscriptions.
/// </summary>
public class SubscriptionEndpoints : IEndpoint
{
    private const string Scheme = JwtBearerDefaults.AuthenticationScheme;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = Scheme)] async (BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.ListPlansAsync(ct)))
            .Produces<ListPlansResponse>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = Scheme)] async (SubscribeRequest request, HttpContext http, BillingService billing, CancellationToken ct) =>
            {
                var dto = await billing.SubscribeAsync(http.User.Identity!.Name!, request.PlanHandle, ct);
                return Results.Created($"api/subscriptions/{dto.Id}", dto);
            })
            .Produces<SubscriptionDto>(StatusCodes.Status201Created).WithTags("SubscriptionEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId}",
            [Authorize(AuthenticationSchemes = Scheme)] async (int subscriptionId, HttpContext http, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.GetSubscriptionAsync(http.User.Identity!.Name!, subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId}/pause",
            [Authorize(AuthenticationSchemes = Scheme)] async (int subscriptionId, HttpContext http, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.PauseAsync(http.User.Identity!.Name!, subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId}/resume",
            [Authorize(AuthenticationSchemes = Scheme)] async (int subscriptionId, HttpContext http, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.ResumeAsync(http.User.Identity!.Name!, subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = Scheme)] async (int subscriptionId, HttpContext http, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.CancelAsync(http.User.Identity!.Name!, subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId}/restart",
            [Authorize(AuthenticationSchemes = Scheme)] async (int subscriptionId, HttpContext http, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.RestartAsync(http.User.Identity!.Name!, subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = Scheme)] async (int subscriptionId, SwitchPlanRequest request, HttpContext http, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.SwitchPlanAsync(http.User.Identity!.Name!, subscriptionId, request.PlanHandle, ct)))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId}/usage",
            [Authorize(AuthenticationSchemes = Scheme)] async (int subscriptionId, string? date, HttpContext http, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.UsageAsync(http.User.Identity!.Name!, subscriptionId, date, ct)))
            .Produces<UsageResponse>().WithTags("SubscriptionEndpoints");
    }
}

/// <summary>
/// Staff endpoints (administrators only).
/// </summary>
public class BillingAdminEndpoints : IEndpoint
{
    private const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    private const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = Admins, AuthenticationSchemes = Scheme)] async (CreatePlanRequest request, BillingService billing, CancellationToken ct) =>
            {
                var plan = await billing.CreatePlanAsync(request, ct);
                return Results.Created($"api/admin/plans/{plan.Id}", plan);
            })
            .Produces<PlanDto>(StatusCodes.Status201Created).WithTags("BillingAdminEndpoints");

        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = Admins, AuthenticationSchemes = Scheme)] async (int planId, CurrencyPriceRequest request, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.SetCurrencyPriceAsync(planId, request, ct)))
            .Produces<CurrencyPriceDto>().WithTags("BillingAdminEndpoints");

        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
            [Authorize(Roles = Admins, AuthenticationSchemes = Scheme)] async (int subscriptionId, NextBillingDateRequest request, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.SetNextBillingDateAsync(subscriptionId, request.Date, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingAdminEndpoints");
    }
}

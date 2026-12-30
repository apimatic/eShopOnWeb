using System.Security.Claims;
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

/// <summary>Lists the plans a shopper can subscribe to.</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (PlanCatalog plans, CancellationToken ct) => Results.Ok(await plans.ListAsync(ct)))
            .Produces<PlansResponse>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Subscribes the signed-in shopper to a plan.</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, ClaimsPrincipal user, SubscriptionService svc, CancellationToken ct) =>
            {
                var (dto, created) = await svc.SubscribeAsync(user, request.PlanHandle, ct);
                return created ? Results.Created($"api/subscriptions/{dto.Id}", dto) : Results.Ok(dto);
            })
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Shows one of the shopper's subscriptions, including whether it is paid.</summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, SubscriptionService svc, CancellationToken ct) =>
                Results.Ok(await svc.GetAsync(user, subscriptionId, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Pause, resume, cancel, restart and switch plan on one of the shopper's subscriptions.</summary>
public class SubscriptionActionEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        const string scheme = JwtBearerDefaults.AuthenticationScheme;
        app.MapPost("api/subscriptions/{subscriptionId}/pause",
            [Authorize(AuthenticationSchemes = scheme)] async
            (int subscriptionId, ClaimsPrincipal user, SubscriptionService svc, CancellationToken ct) =>
                Results.Ok(await svc.PauseAsync(user, subscriptionId, ct))).WithTags("BillingEndpoints");
        app.MapPost("api/subscriptions/{subscriptionId}/resume",
            [Authorize(AuthenticationSchemes = scheme)] async
            (int subscriptionId, ClaimsPrincipal user, SubscriptionService svc, CancellationToken ct) =>
                Results.Ok(await svc.ResumeAsync(user, subscriptionId, ct))).WithTags("BillingEndpoints");
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = scheme)] async
            (int subscriptionId, ClaimsPrincipal user, SubscriptionService svc, CancellationToken ct) =>
                Results.Ok(await svc.CancelAsync(user, subscriptionId, ct))).WithTags("BillingEndpoints");
        app.MapPost("api/subscriptions/{subscriptionId}/restart",
            [Authorize(AuthenticationSchemes = scheme)] async
            (int subscriptionId, ClaimsPrincipal user, SubscriptionService svc, CancellationToken ct) =>
                Results.Ok(await svc.RestartAsync(user, subscriptionId, ct))).WithTags("BillingEndpoints");
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = scheme)] async
            (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, SubscriptionService svc, CancellationToken ct) =>
                Results.Ok(await svc.SwitchAsync(user, subscriptionId, request.PlanHandle, ct))).WithTags("BillingEndpoints");
    }
}

/// <summary>Metered usage of a subscription on one day.</summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}/usage",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, string? date, ClaimsPrincipal user, SubscriptionService svc, CancellationToken ct) =>
                Results.Ok(await svc.UsageAsync(user, subscriptionId, date, ct)))
            .Produces<UsageDayResponse>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Staff: add a plan, price it in another currency, set a subscriber's next billing date.</summary>
public class AdminBillingEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        const string admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
        const string scheme = JwtBearerDefaults.AuthenticationScheme;

        app.MapPost("api/admin/plans",
            [Authorize(Roles = admin, AuthenticationSchemes = scheme)] async
            (CreatePlanRequest request, AdminPlanService svc, CancellationToken ct) =>
            {
                var plan = await svc.CreatePlanAsync(request, ct);
                return Results.Created($"api/plans", plan);
            })
            .Produces<PlanDto>(201)
            .WithTags("BillingEndpoints");

        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = admin, AuthenticationSchemes = scheme)] async
            (int planId, CurrencyPriceRequest request, AdminPlanService svc, CancellationToken ct) =>
                Results.Ok(await svc.SetCurrencyPriceAsync(planId, request, ct)))
            .Produces<CurrencyPriceResponse>()
            .WithTags("BillingEndpoints");

        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
            [Authorize(Roles = admin, AuthenticationSchemes = scheme)] async
            (int subscriptionId, NextBillingDateRequest request, SubscriptionService svc, CancellationToken ct) =>
                Results.Ok(await svc.SetNextBillingDateAsync(subscriptionId, request.Date, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

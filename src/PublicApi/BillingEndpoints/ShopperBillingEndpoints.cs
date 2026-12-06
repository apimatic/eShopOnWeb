using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// Plans and subscriptions for the signed-in shopper. The caller's identity comes from the JWT.
/// </summary>
public class ShopperBillingEndpoints : IEndpoint
{
    private const string TAG = "BillingEndpoints";
    private const string SCHEME = JwtBearerDefaults.AuthenticationScheme;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = SCHEME)] async (BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.ListPlansAsync(ct)))
            .Produces<System.Collections.Generic.List<PlanDto>>().WithTags(TAG);

        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = SCHEME)] async (SubscribeRequest request, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
            {
                var sub = await billing.SubscribeAsync(Who(user), request.PlanHandle, ct);
                return Results.Created($"api/subscriptions/{sub.Id}", sub);
            }).Produces<SubscriptionDto>(201).WithTags(TAG);

        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = SCHEME)] async (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.GetAsync(Who(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags(TAG);

        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = SCHEME)] async (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.PauseAsync(Who(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags(TAG);

        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = SCHEME)] async (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.ResumeAsync(Who(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags(TAG);

        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = SCHEME)] async (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.CancelAsync(Who(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags(TAG);

        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = SCHEME)] async (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.RestartAsync(Who(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags(TAG);

        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = SCHEME)] async (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.SwitchPlanAsync(Who(user), subscriptionId, request.PlanHandle, ct)))
            .Produces<SubscriptionDto>().WithTags(TAG);

        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = SCHEME)] async (int subscriptionId, string? date, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.GetUsageAsync(Who(user), subscriptionId, date, ct)))
            .Produces<UsageDto>().WithTags(TAG);
    }

    private static string Who(ClaimsPrincipal user) =>
        user.Identity?.Name ?? throw BillingException.BadRequest("The token carries no user name.");
}

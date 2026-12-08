using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public record SubscribeRequest(string? PlanHandle);

public record SwitchPlanRequest(string? PlanHandle);

/// <summary>
/// Shopper subscription endpoints. The caller is always the JWT's user; ownership is checked per subscription.
/// </summary>
public class SubscriptionEndpoints : IEndpoint
{
    private const string Jwt = JwtBearerDefaults.AuthenticationScheme;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
                [Authorize(AuthenticationSchemes = Jwt)] async
                    (SubscribeRequest request, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                    Results.Ok(await billing.SubscribeAsync(user.Identity?.Name, request.PlanHandle, ct)))
            .Produces<SubscriptionView>().WithTags("SubscriptionEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId}",
                [Authorize(AuthenticationSchemes = Jwt)] async
                    (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                    Results.Ok(await billing.GetSubscriptionAsync(user.Identity?.Name, subscriptionId, ct)))
            .Produces<SubscriptionView>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId}/pause",
                [Authorize(AuthenticationSchemes = Jwt)] async
                    (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                    Results.Ok(await billing.PauseAsync(user.Identity?.Name, subscriptionId, ct)))
            .Produces<SubscriptionView>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId}/resume",
                [Authorize(AuthenticationSchemes = Jwt)] async
                    (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                    Results.Ok(await billing.ResumeAsync(user.Identity?.Name, subscriptionId, ct)))
            .Produces<SubscriptionView>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
                [Authorize(AuthenticationSchemes = Jwt)] async
                    (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                    Results.Ok(await billing.CancelAsync(user.Identity?.Name, subscriptionId, ct)))
            .Produces<SubscriptionView>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId}/restart",
                [Authorize(AuthenticationSchemes = Jwt)] async
                    (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                    Results.Ok(await billing.RestartAsync(user.Identity?.Name, subscriptionId, ct)))
            .Produces<SubscriptionView>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId}/switch",
                [Authorize(AuthenticationSchemes = Jwt)] async
                    (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                    Results.Ok(await billing.SwitchAsync(user.Identity?.Name, subscriptionId, request.PlanHandle, ct)))
            .Produces<SubscriptionView>().WithTags("SubscriptionEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId}/usage",
                [Authorize(AuthenticationSchemes = Jwt)] async
                    (int subscriptionId, string? date, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                    Results.Ok(await billing.UsageAsync(user.Identity?.Name, subscriptionId, date, ct)))
            .Produces<UsageView>().WithTags("SubscriptionEndpoints");
    }
}

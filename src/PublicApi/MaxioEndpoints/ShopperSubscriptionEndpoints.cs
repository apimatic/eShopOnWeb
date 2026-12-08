using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.MaxioEndpoints;

/// <summary>
/// Plans and subscriptions for the signed-in shopper. The shopper identity comes from the JWT.
/// </summary>
public class ShopperSubscriptionEndpoints : IEndpoint
{
    private const string Tag = "SubscriptionEndpoints";

    internal static string Identity(ClaimsPrincipal user)
    {
        var name = user.FindFirstValue(ClaimTypes.Name) ?? user.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name))
            throw new BillingException(401, "The token does not identify a shopper.");
        return name;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        const string scheme = JwtBearerDefaults.AuthenticationScheme;

        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = scheme)] async (MaxioBillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.ListPlans(ct)))
            .Produces<ListPlansResponse>().WithTags(Tag);

        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = scheme)] async (SubscribeRequest request, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
            {
                var created = await billing.Subscribe(Identity(user), request.PlanHandle, ct);
                return Results.Created($"api/subscriptions/{created.SubscriptionId}", created);
            })
            .Produces<SubscriptionDto>(StatusCodes.Status201Created).WithTags(Tag);

        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = scheme)] async (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.GetSubscription(Identity(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags(Tag);

        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = scheme)] async (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.Pause(Identity(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags(Tag);

        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = scheme)] async (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.Resume(Identity(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags(Tag);

        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = scheme)] async (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.Cancel(Identity(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags(Tag);

        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = scheme)] async (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.Restart(Identity(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags(Tag);

        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = scheme)] async (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.SwitchPlan(Identity(user), subscriptionId, request.PlanHandle, ct)))
            .Produces<SubscriptionDto>().WithTags(Tag);

        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = scheme)] async (int subscriptionId, string? date, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.GetUsage(Identity(user), subscriptionId, date, ct)))
            .Produces<UsageResponse>().WithTags(Tag);
    }
}

using System;
using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.eShopWeb.PublicApi.Middleware;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public record SubscribeRequest(string? PlanHandle);
public record SwitchPlanRequest(string? PlanHandle);

/// <summary>Shopper-facing subscription routes. The shopper is always the JWT's own identity.</summary>
public class ShopperSubscriptionEndpoints : IEndpoint
{
    private const string Tag = "SubscriptionEndpoints";

    public void AddRoute(IEndpointRouteBuilder app)
    {
        var auth = new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme };

        app.MapGet("api/plans", async (MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(await billing.ListPlansAsync(ct)))
            .RequireAuthorization(auth).WithTags(Tag);

        app.MapPost("api/subscriptions", async (SubscribeRequest request, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
            {
                var sub = await billing.SubscribeAsync(user.Identity?.Name, request.PlanHandle, ct);
                return Results.Created($"api/subscriptions/{sub.Id}", sub);
            })
            .RequireAuthorization(auth).WithTags(Tag);

        app.MapGet("api/subscriptions/{subscriptionId:int}", async (int subscriptionId, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(await billing.GetSubscriptionAsync(user.Identity?.Name, subscriptionId, ct)))
            .RequireAuthorization(auth).WithTags(Tag);

        app.MapPost("api/subscriptions/{subscriptionId:int}/pause", async (int subscriptionId, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(await billing.PauseAsync(user.Identity?.Name, subscriptionId, ct)))
            .RequireAuthorization(auth).WithTags(Tag);

        app.MapPost("api/subscriptions/{subscriptionId:int}/resume", async (int subscriptionId, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(await billing.ResumeAsync(user.Identity?.Name, subscriptionId, ct)))
            .RequireAuthorization(auth).WithTags(Tag);

        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel", async (int subscriptionId, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(await billing.CancelAsync(user.Identity?.Name, subscriptionId, ct)))
            .RequireAuthorization(auth).WithTags(Tag);

        app.MapPost("api/subscriptions/{subscriptionId:int}/restart", async (int subscriptionId, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(await billing.RestartAsync(user.Identity?.Name, subscriptionId, ct)))
            .RequireAuthorization(auth).WithTags(Tag);

        app.MapPost("api/subscriptions/{subscriptionId:int}/switch", async (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(await billing.SwitchAsync(user.Identity?.Name, subscriptionId, request.PlanHandle, ct)))
            .RequireAuthorization(auth).WithTags(Tag);

        app.MapGet("api/subscriptions/{subscriptionId:int}/usage", async (int subscriptionId, string? date, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
            {
                if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", out var day))
                    throw new ApiProblemException(400, "Query parameter 'date' is required and must look like YYYY-MM-DD.");
                return Results.Ok(await billing.UsageAsync(user.Identity?.Name, subscriptionId, day, ct));
            })
            .RequireAuthorization(auth).WithTags(Tag);
    }
}

using System;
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

public record SubscribeRequest(string? PlanHandle);
public record SwitchPlanRequest(string? PlanHandle);

/// <summary>
/// Shopper-facing subscription billing. The caller's identity is the JWT's name claim; a shopper only ever
/// reaches their own subscriptions.
/// </summary>
public class SubscriptionEndpoints : IEndpoint
{
    private const string JWT = JwtBearerDefaults.AuthenticationScheme;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = JWT)] (MaxioBillingService billing, CancellationToken ct) => Run(async () =>
                Results.Ok(await billing.ListPlansAsync(ct))))
            .Produces<PlansResponse>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JWT)] (SubscribeRequest request, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) => Run(async () =>
            {
                var sub = await billing.SubscribeAsync(Name(user), request.PlanHandle, ct);
                return Results.Created($"api/subscriptions/{sub.Id}", sub);
            }))
            .Produces<SubscriptionDto>(StatusCodes.Status201Created).WithTags("SubscriptionEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = JWT)] (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) => Run(async () =>
                Results.Ok(await billing.GetSubscriptionAsync(Name(user), subscriptionId, ct))))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = JWT)] (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) => Run(async () =>
                Results.Ok(await billing.PauseAsync(Name(user), subscriptionId, ct))))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = JWT)] (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) => Run(async () =>
                Results.Ok(await billing.ResumeAsync(Name(user), subscriptionId, ct))))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = JWT)] (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) => Run(async () =>
                Results.Ok(await billing.CancelAsync(Name(user), subscriptionId, ct))))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = JWT)] (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) => Run(async () =>
                Results.Ok(await billing.RestartAsync(Name(user), subscriptionId, ct))))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JWT)] (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) => Run(async () =>
                Results.Ok(await billing.SwitchAsync(Name(user), subscriptionId, request.PlanHandle, ct))))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = JWT)] (int subscriptionId, string? date, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) => Run(async () =>
                Results.Ok(await billing.UsageForDayAsync(Name(user), subscriptionId, date, ct))))
            .Produces<UsageResponse>().WithTags("SubscriptionEndpoints");
    }

    private static string Name(ClaimsPrincipal user) => user.Identity?.Name ?? string.Empty;

    /// <summary>Answers a refused request with its 4xx/5xx status and a reason instead of an unhandled 500.</summary>
    internal static async Task<IResult> Run(Func<Task<IResult>> action)
    {
        try { return await action(); }
        catch (BillingException ex)
        {
            return Results.Json(new BlazorShared.Models.ErrorDetails { StatusCode = ex.StatusCode, Message = ex.Message }, statusCode: ex.StatusCode);
        }
    }
}

using System;
using System.Globalization;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;
using static Microsoft.eShopWeb.PublicApi.BillingEndpoints.BillingEndpointSupport;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public record SubscribeRequest(string? PlanHandle);

public record SwitchPlanRequest(string? PlanHandle);

/// <summary>Shopper endpoints: any signed-in user, identified by the JWT.</summary>
public class ShopperBillingEndpoints : IEndpoint
{
    private const string Tag = "BillingEndpoints";

    public void AddRoute(IEndpointRouteBuilder app)
    {
        const string scheme = JwtBearerDefaults.AuthenticationScheme;

        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = scheme)] async (ClaimsPrincipal user, IMaxioBilling billing) =>
                UserName(user) is { } u ? await RunAsync(() => billing.ListPlansAsync(u)) : Unauthenticated())
            .Produces<PlanDto[]>().WithTags(Tag);

        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = scheme)] async (SubscribeRequest request, ClaimsPrincipal user, IMaxioBilling billing) =>
                UserName(user) is { } u ? await RunAsync(() => billing.SubscribeAsync(u, request.PlanHandle ?? ""), 201) : Unauthenticated())
            .Produces<SubscriptionDto>(201).WithTags(Tag);

        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = scheme)] async (int subscriptionId, ClaimsPrincipal user, IMaxioBilling billing) =>
                UserName(user) is { } u ? await RunAsync(() => billing.GetSubscriptionAsync(u, subscriptionId)) : Unauthenticated())
            .Produces<SubscriptionDto>().WithTags(Tag);

        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = scheme)] async (int subscriptionId, ClaimsPrincipal user, IMaxioBilling billing) =>
                UserName(user) is { } u ? await RunAsync(() => billing.PauseAsync(u, subscriptionId)) : Unauthenticated())
            .Produces<SubscriptionDto>().WithTags(Tag);

        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = scheme)] async (int subscriptionId, ClaimsPrincipal user, IMaxioBilling billing) =>
                UserName(user) is { } u ? await RunAsync(() => billing.ResumeAsync(u, subscriptionId)) : Unauthenticated())
            .Produces<SubscriptionDto>().WithTags(Tag);

        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = scheme)] async (int subscriptionId, ClaimsPrincipal user, IMaxioBilling billing) =>
                UserName(user) is { } u ? await RunAsync(() => billing.CancelAsync(u, subscriptionId)) : Unauthenticated())
            .Produces<SubscriptionDto>().WithTags(Tag);

        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = scheme)] async (int subscriptionId, ClaimsPrincipal user, IMaxioBilling billing) =>
                UserName(user) is { } u ? await RunAsync(() => billing.RestartAsync(u, subscriptionId)) : Unauthenticated())
            .Produces<SubscriptionDto>().WithTags(Tag);

        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = scheme)] async (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, IMaxioBilling billing) =>
                UserName(user) is { } u ? await RunAsync(() => billing.SwitchAsync(u, subscriptionId, request.PlanHandle ?? "")) : Unauthenticated())
            .Produces<SubscriptionDto>().WithTags(Tag);

        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = scheme)] async (int subscriptionId, string? date, ClaimsPrincipal user, IMaxioBilling billing) =>
            {
                if (UserName(user) is not { } u) return Unauthenticated();
                if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                    return Reason(400, "The 'date' query parameter is required and must be YYYY-MM-DD.");
                return await RunAsync(() => billing.GetUsageAsync(u, subscriptionId, day));
            })
            .Produces<UsageDayDto>().WithTags(Tag);
    }
}

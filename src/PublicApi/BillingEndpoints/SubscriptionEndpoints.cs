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

public record SubscribeRequest(string? PlanHandle);
public record SwitchPlanRequest(string? PlanHandle);
public record NextBillingDateRequest(string? Date);

/// <summary>A signed-in shopper's own subscriptions (identity from the JWT).</summary>
public class SubscriptionEndpoints : IEndpoint
{
    private const string JWT = JwtBearerDefaults.AuthenticationScheme;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JWT)]
            (SubscribeRequest request, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                BillingResults.RunAsync(() => billing.SubscribeAsync(BillingResults.UserName(user), request.PlanHandle, ct),
                    sub => Results.Created($"api/subscriptions/{sub.Id}", sub)))
            .Produces<SubscriptionDto>(201).WithTags("BillingEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = JWT)]
            (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                BillingResults.RunAsync(() => billing.GetSubscriptionAsync(BillingResults.UserName(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = JWT)]
            (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                BillingResults.RunAsync(() => billing.PauseAsync(BillingResults.UserName(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = JWT)]
            (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                BillingResults.RunAsync(() => billing.ResumeAsync(BillingResults.UserName(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = JWT)]
            (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                BillingResults.RunAsync(() => billing.CancelAsync(BillingResults.UserName(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = JWT)]
            (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                BillingResults.RunAsync(() => billing.RestartAsync(BillingResults.UserName(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JWT)]
            (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                BillingResults.RunAsync(() => billing.SwitchAsync(BillingResults.UserName(user), subscriptionId, request.PlanHandle, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = JWT)]
            (int subscriptionId, string? date, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                BillingResults.RunAsync(() => billing.GetUsageAsync(BillingResults.UserName(user), subscriptionId, date, ct)))
            .Produces<UsageResponse>().WithTags("BillingEndpoints");
    }
}

/// <summary>Staff set the date a subscriber is next billed.</summary>
public class NextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (int subscriptionId, NextBillingDateRequest request, BillingService billing, CancellationToken ct) =>
                BillingResults.RunAsync(() => billing.SetNextBillingDateAsync(subscriptionId, request.Date, ct)))
            .Produces<NextBillingDateDto>().WithTags("BillingEndpoints");
    }
}

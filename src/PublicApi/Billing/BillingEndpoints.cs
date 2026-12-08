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

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Subscription billing endpoints. The caller's identity and role come from the JWT; every failure the
/// app cannot carry out answers a 4xx/5xx with a reason.
/// </summary>
public class BillingEndpoints : IEndpoint
{
    private const string Jwt = JwtBearerDefaults.AuthenticationScheme;
    private const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        // ---- shoppers
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = Jwt)] (BillingService s, CancellationToken ct) =>
                Run(async () => Results.Ok(await s.ListPlans(ct))))
            .Produces<PlanListDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = Jwt)] (SubscribeRequest request, ClaimsPrincipal user, BillingService s, CancellationToken ct) =>
                Run(async () =>
                {
                    var dto = await s.Subscribe(UserName(user), request?.PlanHandle, ct);
                    return Results.Created($"api/subscriptions/{dto.SubscriptionId}", dto);
                }))
            .Produces<SubscriptionDto>(StatusCodes.Status201Created).WithTags("BillingEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = Jwt)] (int subscriptionId, ClaimsPrincipal user, BillingService s, CancellationToken ct) =>
                Run(async () => Results.Ok(await s.GetSubscription(UserName(user), subscriptionId, ct))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = Jwt)] (int subscriptionId, ClaimsPrincipal user, BillingService s, CancellationToken ct) =>
                Run(async () => Results.Ok(await s.Pause(UserName(user), subscriptionId, ct))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = Jwt)] (int subscriptionId, ClaimsPrincipal user, BillingService s, CancellationToken ct) =>
                Run(async () => Results.Ok(await s.Resume(UserName(user), subscriptionId, ct))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = Jwt)] (int subscriptionId, ClaimsPrincipal user, BillingService s, CancellationToken ct) =>
                Run(async () => Results.Ok(await s.Cancel(UserName(user), subscriptionId, ct))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = Jwt)] (int subscriptionId, ClaimsPrincipal user, BillingService s, CancellationToken ct) =>
                Run(async () => Results.Ok(await s.Restart(UserName(user), subscriptionId, ct))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = Jwt)] (int subscriptionId, SwitchRequest request, ClaimsPrincipal user, BillingService s, CancellationToken ct) =>
                Run(async () => Results.Ok(await s.Switch(UserName(user), subscriptionId, request?.PlanHandle, ct))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = Jwt)] (int subscriptionId, string? date, ClaimsPrincipal user, BillingService s, CancellationToken ct) =>
                Run(async () => Results.Ok(await s.GetUsage(UserName(user), subscriptionId, date, ct))))
            .Produces<UsageDto>().WithTags("BillingEndpoints");

        // ---- staff
        app.MapPost("api/admin/plans",
            [Authorize(Roles = Admins, AuthenticationSchemes = Jwt)] (CreatePlanRequest request, BillingService s, CancellationToken ct) =>
                Run(async () =>
                {
                    var plan = await s.CreatePlan(request ?? new CreatePlanRequest(null, null, null, null), ct);
                    return Results.Created($"api/plans", plan);
                }))
            .Produces<PlanDto>(StatusCodes.Status201Created).WithTags("BillingEndpoints");

        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = Admins, AuthenticationSchemes = Jwt)] (int planId, CurrencyPriceRequest request, BillingService s, CancellationToken ct) =>
                Run(async () => Results.Ok(await s.AddCurrencyPrice(planId, request ?? new CurrencyPriceRequest(null, null), ct))))
            .Produces<CurrencyPriceDto>().WithTags("BillingEndpoints");

        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = Admins, AuthenticationSchemes = Jwt)] (int subscriptionId, NextBillingDateRequest request, BillingService s, CancellationToken ct) =>
                Run(async () => Results.Ok(await s.SetNextBillingDate(subscriptionId, request?.Date, ct))))
            .Produces<NextBillingDateDto>().WithTags("BillingEndpoints");
    }

    private static string UserName(ClaimsPrincipal user)
    {
        var name = user.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(401, "The token does not identify a user.");
        return name;
    }

    /// <summary>Turns a <see cref="BillingException"/> into a JSON error with the same shape as the rest of the API.</summary>
    private static async Task<IResult> Run(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (BillingException ex)
        {
            return Results.Json(new BlazorShared.Models.ErrorDetails { StatusCode = ex.Status, Message = ex.Message },
                statusCode: ex.Status);
        }
    }
}

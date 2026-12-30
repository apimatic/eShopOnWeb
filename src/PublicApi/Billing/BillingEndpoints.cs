using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal static class BillingResults
{
    public const string TAG = "BillingEndpoints";
    public const string ADMIN = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    /// <summary>Runs a handler; a refusal becomes a 4xx/5xx with a reason, in the project's ErrorDetails shape.</summary>
    public static async Task<IResult> Run(Func<Task<IResult>> handler)
    {
        try { return await handler(); }
        catch (BillingException ex) { return Error(ex.Status, ex.Message); }
    }

    public static IResult Error(int status, string message) =>
        Results.Json(new { statusCode = status, message }, statusCode: status);
}

public class PlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (BillingService billing) =>
                await BillingResults.Run(async () => Results.Ok(await billing.ListPlans())))
            .Produces<PlansResponse>().WithTags(BillingResults.TAG);
    }
}

public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (SubscribeRequest request, ClaimsPrincipal user, BillingService billing) =>
                await BillingResults.Run(async () =>
                {
                    var (dto, created) = await billing.Subscribe(user, request?.PlanHandle);
                    return created ? Results.Created($"api/subscriptions/{dto.Id}", dto) : Results.Ok(dto);
                }))
            .Produces<SubscriptionDto>().WithTags(BillingResults.TAG);
    }
}

public class SubscriptionGetEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, ClaimsPrincipal user, BillingService billing) =>
                await BillingResults.Run(async () => Results.Ok(await billing.GetSubscription(user, subscriptionId))))
            .Produces<SubscriptionDto>().WithTags(BillingResults.TAG);
    }
}

public class SubscriptionPauseEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, ClaimsPrincipal user, BillingService billing) =>
                await BillingResults.Run(async () => Results.Ok(await billing.Pause(user, subscriptionId))))
            .Produces<SubscriptionDto>().WithTags(BillingResults.TAG);
    }
}

public class SubscriptionResumeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, ClaimsPrincipal user, BillingService billing) =>
                await BillingResults.Run(async () => Results.Ok(await billing.Resume(user, subscriptionId))))
            .Produces<SubscriptionDto>().WithTags(BillingResults.TAG);
    }
}

public class SubscriptionCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, ClaimsPrincipal user, BillingService billing) =>
                await BillingResults.Run(async () => Results.Ok(await billing.Cancel(user, subscriptionId))))
            .Produces<SubscriptionDto>().WithTags(BillingResults.TAG);
    }
}

public class SubscriptionRestartEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, ClaimsPrincipal user, BillingService billing) =>
                await BillingResults.Run(async () => Results.Ok(await billing.Restart(user, subscriptionId))))
            .Produces<SubscriptionDto>().WithTags(BillingResults.TAG);
    }
}

public class SubscriptionSwitchEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, SwitchRequest request, ClaimsPrincipal user, BillingService billing) =>
                await BillingResults.Run(async () => Results.Ok(await billing.Switch(user, subscriptionId, request?.PlanHandle))))
            .Produces<SubscriptionDto>().WithTags(BillingResults.TAG);
    }
}

public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, string? date, ClaimsPrincipal user, BillingService billing) =>
                await BillingResults.Run(async () => Results.Ok(await billing.Usage(user, subscriptionId, date))))
            .Produces<UsageResponse>().WithTags(BillingResults.TAG);
    }
}

public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BillingResults.ADMIN, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (CreatePlanRequest request, BillingService billing) =>
                await BillingResults.Run(async () =>
                {
                    var plan = await billing.CreatePlan(request?.Name, request?.MonthlyPrice, request?.BrandId, request?.Brand);
                    return Results.Created($"api/plans", plan);
                }))
            .Produces<PlanDto>().WithTags(BillingResults.TAG);
    }
}

public class CurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = BillingResults.ADMIN, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int planId, CurrencyPriceRequest request, BillingService billing) =>
                await BillingResults.Run(async () => Results.Ok(await billing.SetCurrencyPrice(planId, request?.Currency, request?.Price))))
            .Produces<CurrencyPriceDto>().WithTags(BillingResults.TAG);
    }
}

public class NextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = BillingResults.ADMIN, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, NextBillingDateRequest request, BillingService billing) =>
                await BillingResults.Run(async () => Results.Ok(await billing.SetNextBillingDate(subscriptionId, request?.Date))))
            .Produces<SubscriptionDto>().WithTags(BillingResults.TAG);
    }
}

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

public record SubscribeRequest(string? PlanHandle);
public record SwitchPlanRequest(string? PlanHandle);
public record CreatePlanRequest(string? Name, decimal? Price, string? Brand);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? Date);

internal static class Billing
{
    public const string JWT = JwtBearerDefaults.AuthenticationScheme;
    public const string TAG = "BillingEndpoints";

    /// <summary>The shopper is whoever the JWT says: the name claim.</summary>
    public static Shopper? ShopperOf(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.Name) is { Length: > 0 } name ? new Shopper(name) : null;

    public static async Task<IResult> Run(Func<Task<IResult>> call)
    {
        try
        {
            return await call();
        }
        catch (BillingException ex)
        {
            return ex.ToResult();
        }
    }

    public static Task<IResult> AsShopper(ClaimsPrincipal user, Func<Shopper, Task<IResult>> call) =>
        Run(() => ShopperOf(user) is { } shopper
            ? call(shopper)
            : Task.FromResult(new BillingException(401, "The token carries no user name.").ToResult()));
}

/// <summary>Lists the plans a shopper can subscribe to</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = Billing.JWT)] (MaxioBillingService billing) =>
                Billing.Run(async () => Results.Ok(await billing.ListPlans())))
            .Produces<PlansResult>().WithTags(Billing.TAG);
    }
}

/// <summary>Subscribes the signed-in shopper to a plan, without card details</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = Billing.JWT)] (SubscribeRequest request, ClaimsPrincipal user, MaxioBillingService billing) =>
                Billing.AsShopper(user, async shopper =>
                {
                    var (sub, created) = await billing.Subscribe(shopper, request.PlanHandle);
                    return Results.Json(sub, statusCode: StatusCodes.Status201Created);
                }))
            .Produces<SubscriptionDto>(StatusCodes.Status201Created).WithTags(Billing.TAG);
    }
}

/// <summary>Shows one of the shopper's subscriptions</summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = Billing.JWT)] (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing) =>
                Billing.AsShopper(user, async shopper => Results.Ok(await billing.Get(shopper, subscriptionId))))
            .Produces<SubscriptionDto>().WithTags(Billing.TAG);
    }
}

/// <summary>Pause, resume, cancel and restart a subscription</summary>
public class SubscriptionStateEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = Billing.JWT)] (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing) =>
                Billing.AsShopper(user, async s => Results.Ok(await billing.Pause(s, subscriptionId))))
            .Produces<SubscriptionDto>().WithTags(Billing.TAG);
        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = Billing.JWT)] (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing) =>
                Billing.AsShopper(user, async s => Results.Ok(await billing.Resume(s, subscriptionId))))
            .Produces<SubscriptionDto>().WithTags(Billing.TAG);
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = Billing.JWT)] (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing) =>
                Billing.AsShopper(user, async s => Results.Ok(await billing.Cancel(s, subscriptionId))))
            .Produces<SubscriptionDto>().WithTags(Billing.TAG);
        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = Billing.JWT)] (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing) =>
                Billing.AsShopper(user, async s => Results.Ok(await billing.Restart(s, subscriptionId))))
            .Produces<SubscriptionDto>().WithTags(Billing.TAG);
    }
}

/// <summary>Switches a subscription (cancelled ones included) to another plan</summary>
public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = Billing.JWT)] (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, MaxioBillingService billing) =>
                Billing.AsShopper(user, async s => Results.Ok(await billing.Switch(s, subscriptionId, request.PlanHandle))))
            .Produces<SubscriptionDto>().WithTags(Billing.TAG);
    }
}

/// <summary>The shopper's metered usage on one day</summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = Billing.JWT)] (int subscriptionId, string? date, ClaimsPrincipal user, MaxioBillingService billing) =>
                Billing.AsShopper(user, async s => Results.Ok(await billing.Usage(s, subscriptionId, date))))
            .Produces<UsageResult>().WithTags(Billing.TAG);
    }
}

/// <summary>Staff: adds a plan</summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = Billing.JWT)]
            (CreatePlanRequest request, MaxioBillingService billing) =>
                Billing.Run(async () =>
                {
                    var (plan, created) = await billing.CreatePlan(request.Name, request.Price, request.Brand);
                    return Results.Json(plan, statusCode: StatusCodes.Status201Created);
                }))
            .Produces<PlanDto>(StatusCodes.Status201Created).WithTags(Billing.TAG);
    }
}

/// <summary>Staff: prices a plan in another currency</summary>
public class CurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = Billing.JWT)]
            (int planId, CurrencyPriceRequest request, MaxioBillingService billing) =>
                Billing.Run(async () => Results.Json(await billing.AddCurrencyPrice(planId, request.Currency, request.Price), statusCode: StatusCodes.Status201Created)))
            .Produces<CurrencyPriceDto>(StatusCodes.Status201Created).WithTags(Billing.TAG);
    }
}

/// <summary>Staff: sets the date a subscriber is next billed</summary>
public class NextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = Billing.JWT)]
            (int subscriptionId, NextBillingDateRequest request, MaxioBillingService billing) =>
                Billing.Run(async () => Results.Ok(await billing.SetNextBillingDate(subscriptionId, request.Date))))
            .Produces<NextBillingDateDto>().WithTags(Billing.TAG);
    }
}

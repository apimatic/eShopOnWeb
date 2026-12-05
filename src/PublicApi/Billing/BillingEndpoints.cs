using System;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal static class BillingEndpointSupport
{
    public const string SchemeJwt = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>Bounds the whole request (all SDK calls, retries included) and turns BillingException into a 4xx/5xx with a reason.</summary>
    public static async Task<IResult> Exec(HttpContext http, Func<CancellationToken, Task<IResult>> action)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        cts.CancelAfter(TimeSpan.FromSeconds(90));
        try
        {
            return await action(cts.Token);
        }
        catch (BillingException ex)
        {
            return Fail(ex.StatusCode, ex.Message);
        }
        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
        {
            return Fail(504, "The billing system did not answer in time.");
        }
    }

    public static IResult Fail(int status, string message) =>
        Results.Json(new ErrorDetails { StatusCode = status, Message = message }, statusCode: status);

    /// <summary>The caller's identity comes from the JWT only.</summary>
    public static async Task<Shopper> ShopperOf(ClaimsPrincipal user, UserManager<ApplicationUser> users)
    {
        var name = user.FindFirst(ClaimTypes.Name)?.Value ?? user.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(401, "The token carries no user name.");
        var email = name.Contains('@') ? name : (await users.FindByNameAsync(name))?.Email;
        return new Shopper(name.Trim().ToLowerInvariant(), email);
    }
}

/// <summary>GET /api/plans</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = BillingEndpointSupport.SchemeJwt)] (HttpContext http, BillingService billing) =>
                BillingEndpointSupport.Exec(http, async ct => Results.Ok(new ListPlansResponse(await billing.ListPlans(ct)))))
            .Produces<ListPlansResponse>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Shopper subscription routes.</summary>
public class SubscriptionEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        const string scheme = BillingEndpointSupport.SchemeJwt;

        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = scheme)] (HttpContext http, ClaimsPrincipal user, UserManager<ApplicationUser> users, BillingService billing, SubscribeRequest request) =>
                BillingEndpointSupport.Exec(http, async ct =>
                {
                    var dto = await billing.Subscribe(await BillingEndpointSupport.ShopperOf(user, users), request?.PlanHandle, ct);
                    return Results.Created($"api/subscriptions/{dto.SubscriptionId}", dto);
                }))
            .Produces<SubscriptionDto>(201).WithTags("BillingEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = scheme)] (HttpContext http, ClaimsPrincipal user, UserManager<ApplicationUser> users, BillingService billing, int subscriptionId) =>
                Run(http, user, users, (s, ct) => billing.GetSubscription(s, subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = scheme)] (HttpContext http, ClaimsPrincipal user, UserManager<ApplicationUser> users, BillingService billing, int subscriptionId) =>
                Run(http, user, users, (s, ct) => billing.Pause(s, subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = scheme)] (HttpContext http, ClaimsPrincipal user, UserManager<ApplicationUser> users, BillingService billing, int subscriptionId) =>
                Run(http, user, users, (s, ct) => billing.Resume(s, subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = scheme)] (HttpContext http, ClaimsPrincipal user, UserManager<ApplicationUser> users, BillingService billing, int subscriptionId) =>
                Run(http, user, users, (s, ct) => billing.Cancel(s, subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = scheme)] (HttpContext http, ClaimsPrincipal user, UserManager<ApplicationUser> users, BillingService billing, int subscriptionId) =>
                Run(http, user, users, (s, ct) => billing.Restart(s, subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = scheme)] (HttpContext http, ClaimsPrincipal user, UserManager<ApplicationUser> users, BillingService billing, int subscriptionId, SwitchPlanRequest request) =>
                Run(http, user, users, (s, ct) => billing.Switch(s, subscriptionId, request?.PlanHandle, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = scheme)] (HttpContext http, ClaimsPrincipal user, UserManager<ApplicationUser> users, BillingService billing, int subscriptionId, string? date) =>
                BillingEndpointSupport.Exec(http, async ct =>
                    Results.Ok(await billing.GetUsage(await BillingEndpointSupport.ShopperOf(user, users), subscriptionId, date, ct))))
            .Produces<UsageDto>().WithTags("BillingEndpoints");
    }

    private static Task<IResult> Run(HttpContext http, ClaimsPrincipal user, UserManager<ApplicationUser> users, Func<Shopper, CancellationToken, Task<SubscriptionDto>> action) =>
        BillingEndpointSupport.Exec(http, async ct => Results.Ok(await action(await BillingEndpointSupport.ShopperOf(user, users), ct)));
}

/// <summary>Staff routes (administrator role, as in CreateCatalogItemEndpoint).</summary>
public class AdminBillingEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = BillingEndpointSupport.SchemeJwt)]
            (HttpContext http, BillingService billing, CreatePlanRequest request) =>
                BillingEndpointSupport.Exec(http, async ct =>
                {
                    var plan = await billing.CreatePlan(request ?? new CreatePlanRequest(null, null, null, null), ct);
                    return Results.Created("api/plans", plan);
                }))
            .Produces<PlanDto>(201).WithTags("BillingEndpoints");

        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = BillingEndpointSupport.SchemeJwt)]
            (HttpContext http, BillingService billing, int planId, CurrencyPriceRequest request) =>
                BillingEndpointSupport.Exec(http, async ct =>
                    Results.Created($"api/admin/plans/{planId}/currency-prices", await billing.AddCurrencyPrice(planId, request ?? new CurrencyPriceRequest(null, null), ct))))
            .Produces<CurrencyPriceDto>(201).WithTags("BillingEndpoints");

        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = BillingEndpointSupport.SchemeJwt)]
            (HttpContext http, BillingService billing, int subscriptionId, NextBillingDateRequest request) =>
                BillingEndpointSupport.Exec(http, async ct =>
                    Results.Ok(await billing.SetNextBillingDate(subscriptionId, request?.Date, ct))))
            .Produces<NextBillingDateDto>().WithTags("BillingEndpoints");
    }
}

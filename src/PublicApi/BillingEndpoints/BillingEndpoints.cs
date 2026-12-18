using System;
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
public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, string? Brand, string? Description);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? Date);

internal static class BillingHttp
{
    public const string Shopper = JwtBearerDefaults.AuthenticationScheme;
    public const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    /// <summary>The caller's identity comes from the JWT (the name claim); never from the request.</summary>
    public static string User(HttpContext http) =>
        http.User.Identity?.Name is { Length: > 0 } n ? n : throw new BillingException(401, "Sign in to use this endpoint.");

    /// <summary>Turns BillingException into a 4xx/5xx answer carrying the reason.</summary>
    public static async Task<IResult> Answer(Func<Task<IResult>> work)
    {
        try { return await work(); }
        catch (BillingException ex)
        {
            return Results.Json(new { statusCode = ex.Status, message = ex.Message }, statusCode: ex.Status);
        }
    }
}

public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = BillingHttp.Shopper)] (HttpContext http, BillingService billing) =>
                BillingHttp.Answer(async () => Results.Ok(await billing.ListPlans(http.RequestAborted))))
            .Produces<PlansResponse>().WithTags("BillingEndpoints");
}

public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = BillingHttp.Shopper)] (SubscribeRequest request, HttpContext http, BillingService billing) =>
                BillingHttp.Answer(async () =>
                {
                    var (sub, created) = await billing.Subscribe(BillingHttp.User(http), request.PlanHandle, http.RequestAborted);
                    return created ? Results.Created($"api/subscriptions/{sub.Id}", sub) : Results.Ok(sub);
                }))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = BillingHttp.Shopper)] (int subscriptionId, HttpContext http, BillingService billing) =>
                BillingHttp.Answer(async () => Results.Ok(await billing.GetSubscription(BillingHttp.User(http), subscriptionId, http.RequestAborted))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

public class PauseSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = BillingHttp.Shopper)] (int subscriptionId, HttpContext http, BillingService billing) =>
                BillingHttp.Answer(async () => Results.Ok(await billing.Pause(BillingHttp.User(http), subscriptionId, http.RequestAborted))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

public class ResumeSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = BillingHttp.Shopper)] (int subscriptionId, HttpContext http, BillingService billing) =>
                BillingHttp.Answer(async () => Results.Ok(await billing.Resume(BillingHttp.User(http), subscriptionId, http.RequestAborted))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = BillingHttp.Shopper)] (int subscriptionId, HttpContext http, BillingService billing) =>
                BillingHttp.Answer(async () => Results.Ok(await billing.Cancel(BillingHttp.User(http), subscriptionId, http.RequestAborted))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

public class RestartSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = BillingHttp.Shopper)] (int subscriptionId, HttpContext http, BillingService billing) =>
                BillingHttp.Answer(async () => Results.Ok(await billing.Restart(BillingHttp.User(http), subscriptionId, http.RequestAborted))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = BillingHttp.Shopper)] (int subscriptionId, SwitchPlanRequest request, HttpContext http, BillingService billing) =>
                BillingHttp.Answer(async () => Results.Ok(await billing.Switch(BillingHttp.User(http), subscriptionId, request.PlanHandle, http.RequestAborted))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = BillingHttp.Shopper)] (int subscriptionId, string? date, HttpContext http, BillingService billing) =>
                BillingHttp.Answer(async () => Results.Ok(await billing.UsageForDay(BillingHttp.User(http), subscriptionId, date, http.RequestAborted))))
            .Produces<UsageDto>().WithTags("BillingEndpoints");
}

public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BillingHttp.Admins, AuthenticationSchemes = BillingHttp.Shopper)] (CreatePlanRequest request, HttpContext http, BillingService billing) =>
                BillingHttp.Answer(async () =>
                {
                    var plan = await billing.CreatePlan(request.Name, request.MonthlyPrice, request.Brand, request.Description, http.RequestAborted);
                    return Results.Created($"api/plans", plan);
                }))
            .Produces<PlanDto>().WithTags("BillingEndpoints");
}

public class CreateCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = BillingHttp.Admins, AuthenticationSchemes = BillingHttp.Shopper)] (int planId, CurrencyPriceRequest request, HttpContext http, BillingService billing) =>
                BillingHttp.Answer(async () => Results.Ok(await billing.SetCurrencyPrice(planId, request.Currency, request.Price, http.RequestAborted))))
            .Produces<CurrencyPriceDto>().WithTags("BillingEndpoints");
}

public class SetNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = BillingHttp.Admins, AuthenticationSchemes = BillingHttp.Shopper)] (int subscriptionId, NextBillingDateRequest request, HttpContext http, BillingService billing) =>
                BillingHttp.Answer(async () => Results.Ok(await billing.SetNextBillingDate(subscriptionId, request.Date, http.RequestAborted))))
            .Produces<BillingDateDto>().WithTags("BillingEndpoints");
}

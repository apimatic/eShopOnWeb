using System;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.MaxioEndpoints;

public record SubscribeRequest(string? PlanHandle);

public record SwitchPlanRequest(string? PlanHandle);

public record AddPlanRequest(string? Name, decimal MonthlyPrice, int BrandId);

public record CurrencyPriceRequest(string? Currency, decimal Price);

public record NextBillingDateRequest(string? NextBillingDate);

public record PlanListResponse(System.Collections.Generic.IReadOnlyList<PlanView> Plans, bool Truncated);

internal static class BillingHttp
{
    public const string ADMINISTRATORS = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    /// <summary>The shopper's identity comes from the JWT only.</summary>
    public static string? UserName(ClaimsPrincipal user) => user.FindFirstValue(ClaimTypes.Name) ?? user.Identity?.Name;

    /// <summary>Runs a handler; anything the app cannot carry out becomes a 4xx/5xx with a reason.</summary>
    public static async Task<IResult> RunAsync(ClaimsPrincipal? user, Func<string, Task<IResult>> handler)
    {
        try
        {
            var name = user is null ? null : UserName(user);
            if (string.IsNullOrWhiteSpace(name)) return Results.Json(new { reason = "No signed-in user." }, statusCode: 401);
            return await handler(name);
        }
        catch (MaxioFailure e)
        {
            return Results.Json(new { reason = e.Reason }, statusCode: e.Status);
        }
    }

    public static async Task<IResult> RunStaffAsync(Func<Task<IResult>> handler)
    {
        try
        {
            return await handler();
        }
        catch (MaxioFailure e)
        {
            return Results.Json(new { reason = e.Reason }, statusCode: e.Status);
        }
    }
}

/// <summary>Lists the plans a shopper can subscribe to</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                (ClaimsPrincipal user, PlanCatalog plans) => BillingHttp.RunAsync(user, async _ =>
                {
                    var (list, truncated) = await plans.ListOfferedAsync();
                    return Results.Ok(new PlanListResponse(list, truncated));
                }))
            .Produces<PlanListResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Subscribes the signed-in shopper to a plan (no card details)</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                (ClaimsPrincipal user, SubscribeRequest request, BillingService billing) => BillingHttp.RunAsync(user, async name =>
                {
                    var view = await billing.SubscribeAsync(name, request.PlanHandle ?? string.Empty);
                    return Results.Created($"api/subscriptions/{view.Id}", view);
                }))
            .Produces<SubscriptionView>(201)
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Shows one of the shopper's subscriptions</summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                (ClaimsPrincipal user, int subscriptionId, BillingService billing) => BillingHttp.RunAsync(user,
                    async name => Results.Ok(await billing.GetAsync(name, subscriptionId))))
            .Produces<SubscriptionView>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Pause, resume, cancel and restart a subscription</summary>
public class SubscriptionStatusEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        Map(app, "pause", (b, n, id) => b.PauseAsync(n, id));
        Map(app, "resume", (b, n, id) => b.ResumeAsync(n, id));
        Map(app, "cancel", (b, n, id) => b.CancelAsync(n, id));
        Map(app, "restart", (b, n, id) => b.RestartAsync(n, id));
    }

    private static void Map(IEndpointRouteBuilder app, string action, Func<BillingService, string, int, Task<SubscriptionView>> run)
    {
        app.MapPost($"api/subscriptions/{{subscriptionId:int}}/{action}",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                (ClaimsPrincipal user, int subscriptionId, BillingService billing) => BillingHttp.RunAsync(user,
                    async name => Results.Ok(await run(billing, name, subscriptionId))))
            .Produces<SubscriptionView>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Switches a subscription to another plan</summary>
public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                (ClaimsPrincipal user, int subscriptionId, SwitchPlanRequest request, BillingService billing) => BillingHttp.RunAsync(user,
                    async name => Results.Ok(await billing.SwitchAsync(name, subscriptionId, request.PlanHandle ?? string.Empty))))
            .Produces<SubscriptionView>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Shows the metered usage of a subscription on one day</summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                (ClaimsPrincipal user, int subscriptionId, string? date, BillingService billing) => BillingHttp.RunAsync(user,
                    async name => Results.Ok(await billing.UsageAsync(name, subscriptionId, date))))
            .Produces<UsageDay>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Staff: adds a plan</summary>
public class AddPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
                [Authorize(Roles = BillingHttp.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                (AddPlanRequest request, BillingService billing) => BillingHttp.RunStaffAsync(async () =>
                {
                    var plan = await billing.AddPlanAsync(request.Name, request.MonthlyPrice, request.BrandId);
                    return Results.Created($"api/plans", plan);
                }))
            .Produces<PlanView>(201)
            .WithTags("AdminSubscriptionEndpoints");
    }
}

/// <summary>Staff: prices a plan in another currency</summary>
public class AddCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
                [Authorize(Roles = BillingHttp.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                (int planId, CurrencyPriceRequest request, BillingService billing) => BillingHttp.RunStaffAsync(async () =>
                {
                    var price = await billing.AddCurrencyPriceAsync(planId, request.Currency, request.Price);
                    return Results.Created($"api/admin/plans/{planId}/currency-prices", price);
                }))
            .Produces<CurrencyPriceView>(201)
            .WithTags("AdminSubscriptionEndpoints");
    }
}

/// <summary>Staff: sets the date a subscriber is next billed</summary>
public class SetNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
                [Authorize(Roles = BillingHttp.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                (int subscriptionId, NextBillingDateRequest request, BillingService billing) => BillingHttp.RunStaffAsync(async () =>
                    Results.Ok(await billing.SetNextBillingDateAsync(subscriptionId, request.NextBillingDate))))
            .Produces<SubscriptionView>()
            .WithTags("AdminSubscriptionEndpoints");
    }
}

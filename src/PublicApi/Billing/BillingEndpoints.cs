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

public record SubscribeRequest(string? PlanHandle);
public record SwitchRequest(string? PlanHandle);
public record CreatePlanRequest(string? Name, decimal? Price, int? BrandId);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? Date);

internal static class BillingHttp
{
    public const string SHOPPER = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>Runs a handler on a 45 s budget and answers BillingException as a 4xx/5xx with its reason.</summary>
    public static async Task<IResult> Run(Func<CancellationToken, Task<IResult>> handler)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        try { return await handler(budget.Token); }
        catch (BillingException ex)
        {
            return Results.Problem(detail: ex.Message, statusCode: ex.Status, title: ex.Status >= 500 ? "Billing system problem" : "Request cannot be carried out");
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested)
        {
            return Results.Problem(detail: "The billing system did not answer in time.", statusCode: 504);
        }
    }

    public static string Caller(ClaimsPrincipal user) => BillingService.CallerReference(user.FindFirst(ClaimTypes.Name)?.Value);
}

public class PlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = BillingHttp.SHOPPER)] (BillingService billing) =>
                BillingHttp.Run(async ct => Results.Ok(await billing.ListPlans(ct))))
            .Produces<PlanList>().WithTags("BillingEndpoints");
}

public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = BillingHttp.SHOPPER)] (SubscribeRequest request, ClaimsPrincipal user, BillingService billing) =>
                BillingHttp.Run(async ct =>
                {
                    var sub = await billing.Subscribe(BillingHttp.Caller(user), request.PlanHandle, ct);
                    return Results.Created($"api/subscriptions/{sub.Id}", sub);
                }))
            .Produces<SubscriptionDto>(201).WithTags("BillingEndpoints");
}

public class SubscriptionGetEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = BillingHttp.SHOPPER)] (int subscriptionId, ClaimsPrincipal user, BillingService billing) =>
                BillingHttp.Run(async ct => Results.Ok(await billing.Get(BillingHttp.Caller(user), subscriptionId, ct))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

public class SubscriptionStateEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        MapAction(app, "pause", (b, u, id, ct) => b.Pause(u, id, ct));
        MapAction(app, "resume", (b, u, id, ct) => b.Resume(u, id, ct));
        MapAction(app, "cancel", (b, u, id, ct) => b.Cancel(u, id, ct));
        MapAction(app, "restart", (b, u, id, ct) => b.Restart(u, id, ct));
    }

    private static void MapAction(IEndpointRouteBuilder app, string action, Func<BillingService, string, int, CancellationToken, Task<SubscriptionDto>> act) =>
        app.MapPost($"api/subscriptions/{{subscriptionId:int}}/{action}",
            [Authorize(AuthenticationSchemes = BillingHttp.SHOPPER)] (int subscriptionId, ClaimsPrincipal user, BillingService billing) =>
                BillingHttp.Run(async ct => Results.Ok(await act(billing, BillingHttp.Caller(user), subscriptionId, ct))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

public class SubscriptionSwitchEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = BillingHttp.SHOPPER)] (int subscriptionId, SwitchRequest request, ClaimsPrincipal user, BillingService billing) =>
                BillingHttp.Run(async ct => Results.Ok(await billing.Switch(BillingHttp.Caller(user), subscriptionId, request.PlanHandle, ct))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = BillingHttp.SHOPPER)] (int subscriptionId, string? date, ClaimsPrincipal user, BillingService billing) =>
                BillingHttp.Run(async ct => Results.Ok(await billing.UsageForDay(BillingHttp.Caller(user), subscriptionId, date, ct))))
            .Produces<UsageDto>().WithTags("BillingEndpoints");
}

public class AdminCreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = BillingHttp.SHOPPER)] (CreatePlanRequest request, BillingService billing) =>
                BillingHttp.Run(async ct =>
                {
                    var plan = await billing.CreatePlan(request.Name, request.Price, request.BrandId, ct);
                    return Results.Created($"api/plans", plan);
                }))
            .Produces<PlanDto>(201).WithTags("BillingEndpoints");
}

public class AdminCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = BillingHttp.SHOPPER)] (int planId, CurrencyPriceRequest request, BillingService billing) =>
                BillingHttp.Run(async ct => Results.Ok(await billing.SetCurrencyPrice(planId, request.Currency, request.Price, ct))))
            .Produces<CurrencyPriceDto>().WithTags("BillingEndpoints");
}

public class AdminNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = BillingHttp.SHOPPER)] (int subscriptionId, NextBillingDateRequest request, BillingService billing) =>
                BillingHttp.Run(async ct => Results.Ok(await billing.SetNextBillingDate(subscriptionId, request.Date, ct))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

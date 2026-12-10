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

internal static class BillingEndpointHelper
{
    public const string SHOPPER_SCHEME = JwtBearerDefaults.AuthenticationScheme;
    public const string ADMIN_ROLE = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    /// <summary>Runs the action under a 60 s read budget and turns refusals into a 4xx/5xx with a reason.</summary>
    public static async Task<IResult> Run<T>(Func<CancellationToken, Task<T>> action, CancellationToken requestAborted, int successStatus = 200)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        budget.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            var result = await action(budget.Token);
            return successStatus == 200 ? Results.Ok(result) : Results.Json(result, statusCode: successStatus);
        }
        catch (BillingException ex)
        {
            return Results.Json(new { reason = ex.Message }, statusCode: ex.Status);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            return Results.Json(new { reason = "Billing request timed out." }, statusCode: 503);
        }
    }
}

public record SubscribeRequest(string? PlanHandle);
public record SwitchRequest(string? PlanHandle);
public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, int? BrandId);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? Date);

public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = BillingEndpointHelper.SHOPPER_SCHEME)]
            (BillingService svc, CancellationToken ct) => BillingEndpointHelper.Run(c => svc.ListPlans(c), ct))
            .WithTags("BillingEndpoints");
}

public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = BillingEndpointHelper.SHOPPER_SCHEME)]
            (SubscribeRequest request, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                BillingEndpointHelper.Run(c => svc.Subscribe(user, request.PlanHandle, c), ct, 201))
            .WithTags("BillingEndpoints");
}

public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = BillingEndpointHelper.SHOPPER_SCHEME)]
            (int subscriptionId, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                BillingEndpointHelper.Run(c => svc.GetSubscription(user, subscriptionId, c), ct))
            .WithTags("BillingEndpoints");
}

public class PauseSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = BillingEndpointHelper.SHOPPER_SCHEME)]
            (int subscriptionId, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                BillingEndpointHelper.Run(_ => svc.Pause(user, subscriptionId), ct))
            .WithTags("BillingEndpoints");
}

public class ResumeSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = BillingEndpointHelper.SHOPPER_SCHEME)]
            (int subscriptionId, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                BillingEndpointHelper.Run(_ => svc.Resume(user, subscriptionId), ct))
            .WithTags("BillingEndpoints");
}

public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = BillingEndpointHelper.SHOPPER_SCHEME)]
            (int subscriptionId, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                BillingEndpointHelper.Run(_ => svc.Cancel(user, subscriptionId), ct))
            .WithTags("BillingEndpoints");
}

public class RestartSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = BillingEndpointHelper.SHOPPER_SCHEME)]
            (int subscriptionId, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                BillingEndpointHelper.Run(_ => svc.Restart(user, subscriptionId), ct))
            .WithTags("BillingEndpoints");
}

public class SwitchSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = BillingEndpointHelper.SHOPPER_SCHEME)]
            (int subscriptionId, SwitchRequest request, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                BillingEndpointHelper.Run(_ => svc.Switch(user, subscriptionId, request.PlanHandle), ct))
            .WithTags("BillingEndpoints");
}

public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = BillingEndpointHelper.SHOPPER_SCHEME)]
            (int subscriptionId, string? date, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                BillingEndpointHelper.Run(c => svc.Usage(user, subscriptionId, date, c), ct))
            .WithTags("BillingEndpoints");
}

public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BillingEndpointHelper.ADMIN_ROLE, AuthenticationSchemes = BillingEndpointHelper.SHOPPER_SCHEME)]
            (CreatePlanRequest request, BillingService svc, CancellationToken ct) =>
                BillingEndpointHelper.Run(c => svc.CreatePlan(request.Name, request.MonthlyPrice, request.BrandId, c), ct, 201))
            .WithTags("BillingEndpoints");
}

public class CreateCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = BillingEndpointHelper.ADMIN_ROLE, AuthenticationSchemes = BillingEndpointHelper.SHOPPER_SCHEME)]
            (int planId, CurrencyPriceRequest request, BillingService svc, CancellationToken ct) =>
                BillingEndpointHelper.Run(c => svc.AddCurrencyPrice(planId, request.Currency, request.Price, c), ct, 201))
            .WithTags("BillingEndpoints");
}

public class SetNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = BillingEndpointHelper.ADMIN_ROLE, AuthenticationSchemes = BillingEndpointHelper.SHOPPER_SCHEME)]
            (int subscriptionId, NextBillingDateRequest request, BillingService svc, CancellationToken ct) =>
                BillingEndpointHelper.Run(c => svc.SetNextBillingDate(subscriptionId, request.Date, c), ct))
            .WithTags("BillingEndpoints");
}

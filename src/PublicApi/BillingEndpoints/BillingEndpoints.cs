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

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public record SubscribeRequest(string? PlanHandle);

public record SwitchPlanRequest(string? PlanHandle);

public record CreatePlanRequest(string? Name, decimal? Price, int? BrandId);

public record CurrencyPriceRequest(string? Currency, decimal? Price);

public record NextBillingDateRequest(string? Date);

/// <summary>Shared plumbing: identity from the JWT, and 4xx answers with a reason.</summary>
public static class Billing
{
    public const string Shopper = JwtBearerDefaults.AuthenticationScheme;
    public const string Staff = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    public static string UserName(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.Name) is { Length: > 0 } name
            ? name
            : throw new BillingException(401, "The token carries no user name.");

    public static async Task<IResult> Run(Func<Task<IResult>> action, HttpContext http)
    {
        try
        {
            return await action();
        }
        catch (BillingException ex)
        {
            return Results.Problem(detail: ex.Message, statusCode: ex.Status);
        }
        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
        {
            return Results.Problem(detail: "The billing system took too long to answer.", statusCode: StatusCodes.Status504GatewayTimeout);
        }
    }
}

public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
                [Authorize(AuthenticationSchemes = Billing.Shopper)] (MaxioBillingService svc, HttpContext http) =>
                    Billing.Run(async () => Results.Ok(new { plans = await svc.ListPlansAsync(http.RequestAborted) }), http))
            .Produces<object>().WithTags("BillingEndpoints");
    }
}

public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
                [Authorize(AuthenticationSchemes = Billing.Shopper)] (SubscribeRequest request, ClaimsPrincipal user, MaxioBillingService svc, HttpContext http) =>
                    Billing.Run(async () =>
                    {
                        var sub = await svc.SubscribeAsync(Billing.UserName(user), request.PlanHandle);
                        return Results.Json(sub, statusCode: StatusCodes.Status200OK);
                    }, http))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}",
                [Authorize(AuthenticationSchemes = Billing.Shopper)] (int subscriptionId, ClaimsPrincipal user, MaxioBillingService svc, HttpContext http) =>
                    Billing.Run(async () => Results.Ok(await svc.GetSubscriptionAsync(Billing.UserName(user), subscriptionId, http.RequestAborted)), http))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

public class PauseSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
                [Authorize(AuthenticationSchemes = Billing.Shopper)] (int subscriptionId, ClaimsPrincipal user, MaxioBillingService svc, HttpContext http) =>
                    Billing.Run(async () => Results.Ok(await svc.PauseAsync(Billing.UserName(user), subscriptionId)), http))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

public class ResumeSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
                [Authorize(AuthenticationSchemes = Billing.Shopper)] (int subscriptionId, ClaimsPrincipal user, MaxioBillingService svc, HttpContext http) =>
                    Billing.Run(async () => Results.Ok(await svc.ResumeAsync(Billing.UserName(user), subscriptionId)), http))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
                [Authorize(AuthenticationSchemes = Billing.Shopper)] (int subscriptionId, ClaimsPrincipal user, MaxioBillingService svc, HttpContext http) =>
                    Billing.Run(async () => Results.Ok(await svc.CancelAsync(Billing.UserName(user), subscriptionId)), http))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

public class RestartSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
                [Authorize(AuthenticationSchemes = Billing.Shopper)] (int subscriptionId, ClaimsPrincipal user, MaxioBillingService svc, HttpContext http) =>
                    Billing.Run(async () => Results.Ok(await svc.RestartAsync(Billing.UserName(user), subscriptionId)), http))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
                [Authorize(AuthenticationSchemes = Billing.Shopper)] (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, MaxioBillingService svc, HttpContext http) =>
                    Billing.Run(async () => Results.Ok(await svc.SwitchAsync(Billing.UserName(user), subscriptionId, request.PlanHandle)), http))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
                [Authorize(AuthenticationSchemes = Billing.Shopper)] (int subscriptionId, string? date, ClaimsPrincipal user, MaxioBillingService svc, HttpContext http) =>
                    Billing.Run(async () => Results.Ok(await svc.UsageForDayAsync(Billing.UserName(user), subscriptionId, date, http.RequestAborted)), http))
            .Produces<UsageDayDto>().WithTags("BillingEndpoints");
    }
}

public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
                [Authorize(Roles = Billing.Staff, AuthenticationSchemes = Billing.Shopper)] (CreatePlanRequest request, MaxioBillingService svc, HttpContext http) =>
                    Billing.Run(async () => Results.Json(await svc.CreatePlanAsync(request.Name, request.Price, request.BrandId), statusCode: StatusCodes.Status201Created), http))
            .Produces<PlanDto>(StatusCodes.Status201Created).WithTags("BillingEndpoints");
    }
}

public class CurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
                [Authorize(Roles = Billing.Staff, AuthenticationSchemes = Billing.Shopper)] (int planId, CurrencyPriceRequest request, MaxioBillingService svc, HttpContext http) =>
                    Billing.Run(async () => Results.Ok(await svc.SetCurrencyPriceAsync(planId, request.Currency, request.Price)), http))
            .Produces<CurrencyPriceDto>().WithTags("BillingEndpoints");
    }
}

public class NextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
                [Authorize(Roles = Billing.Staff, AuthenticationSchemes = Billing.Shopper)] (int subscriptionId, NextBillingDateRequest request, MaxioBillingService svc, HttpContext http) =>
                    Billing.Run(async () => Results.Ok(await svc.SetNextBillingDateAsync(subscriptionId, request.Date)), http))
            .Produces<NextBillingDateDto>().WithTags("BillingEndpoints");
    }
}

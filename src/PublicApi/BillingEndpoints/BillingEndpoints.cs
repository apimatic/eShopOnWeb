using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

internal static class BillingEndpointSupport
{
    public const string Shopper = "";
    public const string Staff = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    /// <summary>The caller's identity comes from the JWT name claim; without one the request is refused.</summary>
    public static string UserName(ClaimsPrincipal principal) =>
        principal.Identity?.Name is { Length: > 0 } name
            ? name
            : throw new BillingException(401, "The token carries no user name.");

    public static IResult Reply<T>(ClaimOutcome<T> outcome) => Results.Json(outcome.Value, statusCode: outcome.Status);
}

public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (MaxioBillingService billing, HttpContext http) =>
                Results.Ok(await billing.RunAsync(http.RequestAborted, () => billing.ListPlansAsync())))
            .Produces<PlanListDto>()
            .WithTags("BillingEndpoints");
    }
}

public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeBody body, ClaimsPrincipal user, MaxioBillingService billing, HttpContext http) =>
            {
                var name = BillingEndpointSupport.UserName(user);
                var outcome = await billing.RunAsync(http.RequestAborted, () => billing.SubscribeAsync(name, body.PlanHandle));
                return BillingEndpointSupport.Reply(outcome);
            })
            .Produces<SubscriptionDto>(201)
            .WithTags("BillingEndpoints");
    }
}

public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, HttpContext http) =>
            {
                var name = BillingEndpointSupport.UserName(user);
                return Results.Ok(await billing.RunAsync(http.RequestAborted, () => billing.GetSubscriptionAsync(name, subscriptionId)));
            })
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

public class SubscriptionStateEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        Map(app, "pause", (b, u, id) => b.PauseAsync(u, id));
        Map(app, "resume", (b, u, id) => b.ResumeAsync(u, id));
        Map(app, "cancel", (b, u, id) => b.CancelAsync(u, id));
        Map(app, "restart", (b, u, id) => b.RestartAsync(u, id));
    }

    private static void Map(IEndpointRouteBuilder app, string action,
        System.Func<MaxioBillingService, string, int, System.Threading.Tasks.Task<ClaimOutcome<SubscriptionDto>>> run)
    {
        app.MapPost($"api/subscriptions/{{subscriptionId:int}}/{action}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, HttpContext http) =>
            {
                var name = BillingEndpointSupport.UserName(user);
                var outcome = await billing.RunAsync(http.RequestAborted, () => run(billing, name, subscriptionId));
                return BillingEndpointSupport.Reply(outcome);
            })
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchPlanBody body, ClaimsPrincipal user, MaxioBillingService billing, HttpContext http) =>
            {
                var name = BillingEndpointSupport.UserName(user);
                var outcome = await billing.RunAsync(http.RequestAborted, () => billing.SwitchPlanAsync(name, subscriptionId, body.PlanHandle));
                return BillingEndpointSupport.Reply(outcome);
            })
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, string? date, ClaimsPrincipal user, MaxioBillingService billing, HttpContext http) =>
            {
                var name = BillingEndpointSupport.UserName(user);
                return Results.Ok(await billing.RunAsync(http.RequestAborted, () => billing.GetUsageAsync(name, subscriptionId, date)));
            })
            .Produces<UsageDto>()
            .WithTags("BillingEndpoints");
    }
}

public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BillingEndpointSupport.Staff, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreatePlanBody body, MaxioBillingService billing, HttpContext http) =>
            {
                var outcome = await billing.RunAsync(http.RequestAborted, () => billing.CreatePlanAsync(body.Name, body.Price, body.BrandId));
                return BillingEndpointSupport.Reply(outcome);
            })
            .Produces<PlanDto>(201)
            .WithTags("BillingEndpoints");
    }
}

public class AddCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = BillingEndpointSupport.Staff, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int planId, CurrencyPriceBody body, MaxioBillingService billing, HttpContext http) =>
            {
                var outcome = await billing.RunAsync(http.RequestAborted, () => billing.AddCurrencyPriceAsync(planId, body.Currency, body.Price));
                return BillingEndpointSupport.Reply(outcome);
            })
            .Produces<CurrencyPriceDto>(201)
            .WithTags("BillingEndpoints");
    }
}

public class SetNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = BillingEndpointSupport.Staff, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, NextBillingDateBody body, MaxioBillingService billing, HttpContext http) =>
            {
                var outcome = await billing.RunAsync(http.RequestAborted, () => billing.SetNextBillingDateAsync(subscriptionId, body.Date));
                return BillingEndpointSupport.Reply(outcome);
            })
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

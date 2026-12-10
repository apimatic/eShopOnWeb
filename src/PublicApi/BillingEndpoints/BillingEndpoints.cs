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

internal static class Billing
{
    public const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>Runs a handler and turns a BillingException into its 4xx/5xx answer with a reason.</summary>
    public static async Task<IResult> Run(Func<Task<IResult>> handler)
    {
        try
        {
            return await handler();
        }
        catch (BillingException ex)
        {
            return Fail(ex.StatusCode, ex.Message);
        }
    }

    public static IResult Fail(int status, string message) =>
        Results.Json(new { statusCode = status, message }, statusCode: status);

    /// <summary>The caller's identity comes from the JWT's name claim.</summary>
    public static string? UserOf(ClaimsPrincipal principal) => principal.Identity?.Name;
}

/// <summary>Lists the plans a shopper can subscribe to.</summary>
public class ListPlansEndpoint : IEndpoint<IResult, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = Billing.Scheme)] (MaxioBillingService billing) => HandleAsync(billing))
            .Produces<ListPlansResponse>()
            .WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(MaxioBillingService billing) =>
        Billing.Run(async () => Results.Ok(await billing.ListPlansAsync(CancellationToken.None)));
}

/// <summary>Subscribes the signed-in shopper to a plan without card details.</summary>
public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, ClaimsPrincipal, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = Billing.Scheme)] (SubscribeRequest request, ClaimsPrincipal user, MaxioBillingService billing) =>
                HandleAsync(request, user, billing))
            .Produces<SubscriptionDto>(StatusCodes.Status201Created)
            .WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(SubscribeRequest request, ClaimsPrincipal user, MaxioBillingService billing) =>
        Billing.Run(async () =>
        {
            var name = Billing.UserOf(user);
            if (string.IsNullOrEmpty(name)) return Billing.Fail(401, "The token carries no user name.");
            var subscription = await billing.SubscribeAsync(name, request.PlanHandle, CancellationToken.None);
            return Results.Created($"api/subscriptions/{subscription.Id}", subscription);
        });
}

/// <summary>Shows one of the caller's subscriptions, including whether it is paid.</summary>
public class GetSubscriptionEndpoint : IEndpoint<IResult, int, ClaimsPrincipal, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}",
            [Authorize(AuthenticationSchemes = Billing.Scheme)] (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing) =>
                HandleAsync(subscriptionId, user, billing))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing) =>
        Billing.Run(async () => Results.Ok(await billing.GetSubscriptionAsync(Billing.UserOf(user) ?? "", subscriptionId, CancellationToken.None)));
}

public class PauseSubscriptionEndpoint : IEndpoint<IResult, int, ClaimsPrincipal, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/pause",
            [Authorize(AuthenticationSchemes = Billing.Scheme)] (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing) =>
                HandleAsync(subscriptionId, user, billing))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing) =>
        Billing.Run(async () => Results.Ok(await billing.PauseAsync(Billing.UserOf(user) ?? "", subscriptionId, CancellationToken.None)));
}

public class ResumeSubscriptionEndpoint : IEndpoint<IResult, int, ClaimsPrincipal, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/resume",
            [Authorize(AuthenticationSchemes = Billing.Scheme)] (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing) =>
                HandleAsync(subscriptionId, user, billing))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing) =>
        Billing.Run(async () => Results.Ok(await billing.ResumeAsync(Billing.UserOf(user) ?? "", subscriptionId, CancellationToken.None)));
}

public class CancelSubscriptionEndpoint : IEndpoint<IResult, int, ClaimsPrincipal, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = Billing.Scheme)] (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing) =>
                HandleAsync(subscriptionId, user, billing))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing) =>
        Billing.Run(async () => Results.Ok(await billing.CancelAsync(Billing.UserOf(user) ?? "", subscriptionId, CancellationToken.None)));
}

public class RestartSubscriptionEndpoint : IEndpoint<IResult, int, ClaimsPrincipal, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/restart",
            [Authorize(AuthenticationSchemes = Billing.Scheme)] (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing) =>
                HandleAsync(subscriptionId, user, billing))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing) =>
        Billing.Run(async () => Results.Ok(await billing.RestartAsync(Billing.UserOf(user) ?? "", subscriptionId, CancellationToken.None)));
}

public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = Billing.Scheme)] (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, MaxioBillingService billing) =>
                HandleAsync(subscriptionId, request, user, billing))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, MaxioBillingService billing) =>
        Billing.Run(async () => Results.Ok(await billing.SwitchPlanAsync(Billing.UserOf(user) ?? "", subscriptionId, request.PlanHandle, CancellationToken.None)));
}

public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}/usage",
            [Authorize(AuthenticationSchemes = Billing.Scheme)] (int subscriptionId, string? date, ClaimsPrincipal user, MaxioBillingService billing) =>
                HandleAsync(subscriptionId, date, user, billing))
            .Produces<DayUsageDto>()
            .WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(int subscriptionId, string? date, ClaimsPrincipal user, MaxioBillingService billing) =>
        Billing.Run(async () =>
        {
            if (!MaxioBillingService.TryParseDay(date, out var day)) return Billing.Fail(400, "date is required as YYYY-MM-DD.");
            return Results.Ok(await billing.GetUsageAsync(Billing.UserOf(user) ?? "", subscriptionId, day, CancellationToken.None));
        });
}

/// <summary>Staff add a plan (name, monthly price, brand).</summary>
public class CreatePlanEndpoint : IEndpoint<IResult, CreatePlanRequest, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = Billing.Admins, AuthenticationSchemes = Billing.Scheme)] (CreatePlanRequest request, MaxioBillingService billing) =>
                HandleAsync(request, billing))
            .Produces<PlanDto>(StatusCodes.Status201Created)
            .WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(CreatePlanRequest request, MaxioBillingService billing) =>
        Billing.Run(async () =>
        {
            var plan = await billing.CreatePlanAsync(request, CancellationToken.None);
            return Results.Created($"api/plans/{plan.Handle}", plan);
        });
}

/// <summary>Staff price a plan in another currency.</summary>
public class CreateCurrencyPriceEndpoint : IEndpoint<IResult, int, CurrencyPriceRequest, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = Billing.Admins, AuthenticationSchemes = Billing.Scheme)] (int planId, CurrencyPriceRequest request, MaxioBillingService billing) =>
                HandleAsync(planId, request, billing))
            .Produces<CurrencyPriceDto>()
            .WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(int planId, CurrencyPriceRequest request, MaxioBillingService billing) =>
        Billing.Run(async () => Results.Ok(await billing.SetCurrencyPriceAsync(planId, request, CancellationToken.None)));
}

/// <summary>Staff set the date a subscriber is next billed.</summary>
public class SetNextBillingDateEndpoint : IEndpoint<IResult, int, NextBillingDateRequest, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
            [Authorize(Roles = Billing.Admins, AuthenticationSchemes = Billing.Scheme)] (int subscriptionId, NextBillingDateRequest request, MaxioBillingService billing) =>
                HandleAsync(subscriptionId, request, billing))
            .Produces<NextBillingDateDto>()
            .WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(int subscriptionId, NextBillingDateRequest request, MaxioBillingService billing) =>
        Billing.Run(async () => Results.Ok(await billing.SetNextBillingDateAsync(subscriptionId, request.Date, CancellationToken.None)));
}

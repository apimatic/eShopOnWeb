using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.MaxioEndpoints;

public record SubscribeRequest(string? PlanHandle);

public record SwitchPlanRequest(string? PlanHandle);

public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, int? BrandId, string? Brand);

public record CurrencyPriceRequest(string? Currency, decimal? Price);

public record NextBillingDateRequest(string? Date);

/// <summary>Shared plumbing: the caller's identity from the JWT, one total time budget, one error answer.</summary>
internal static class MaxioHttp
{
    public const string SHOPPER_SCHEME = JwtBearerDefaults.AuthenticationScheme;

    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);

    public static async Task<IResult> Run(HttpContext http, Func<CancellationToken, Task<IResult>> work)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return await work(cts.Token);
        }
        catch (MaxioProblemException ex)
        {
            return Problem(ex.Status, ex.Message);
        }
        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
        {
            return Problem(504, "The request took too long. The billing system may or may not have applied it; check before trying again.");
        }
    }

    public static IResult Problem(int status, string message) =>
        Results.Json(new { statusCode = status, message }, statusCode: status);

    public static string? UserName(ClaimsPrincipal user) =>
        string.IsNullOrWhiteSpace(user.Identity?.Name) ? null : user.Identity!.Name!.Trim();

    public static Task<IResult> AsShopper(HttpContext http, Func<string, CancellationToken, Task<IResult>> work)
    {
        var name = UserName(http.User);
        if (name == null)
        {
            return Task.FromResult(Problem(401, "The token does not identify a user."));
        }

        return Run(http, ct => work(name, ct));
    }
}

/// <summary>Lists the plans a shopper can subscribe to</summary>
public class PlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = MaxioHttp.SHOPPER_SCHEME)] (HttpContext http, BillingService billing) =>
                MaxioHttp.Run(http, async ct => Results.Ok(await billing.ListPlansAsync(ct))))
            .Produces<PlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Subscribes the signed-in shopper to a plan</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = MaxioHttp.SHOPPER_SCHEME)] (SubscribeRequest request, HttpContext http, BillingService billing) =>
                MaxioHttp.AsShopper(http, async (user, ct) =>
                {
                    var dto = await billing.SubscribeAsync(user, request.PlanHandle, ct);
                    return Results.Created($"api/subscriptions/{dto.Id}", dto);
                }))
            .Produces<SubscriptionDto>(StatusCodes.Status201Created)
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Shows one of the shopper's subscriptions, with whether anything is owed</summary>
public class SubscriptionGetEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = MaxioHttp.SHOPPER_SCHEME)] (int subscriptionId, HttpContext http, BillingService billing) =>
                MaxioHttp.AsShopper(http, async (user, ct) => Results.Ok(await billing.GetSubscriptionAsync(user, subscriptionId, ct))))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Pauses and resumes a subscription</summary>
public class SubscriptionPauseResumeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = MaxioHttp.SHOPPER_SCHEME)] (int subscriptionId, HttpContext http, BillingService billing) =>
                MaxioHttp.AsShopper(http, async (user, ct) => Results.Ok(await billing.PauseAsync(user, subscriptionId, ct))))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = MaxioHttp.SHOPPER_SCHEME)] (int subscriptionId, HttpContext http, BillingService billing) =>
                MaxioHttp.AsShopper(http, async (user, ct) => Results.Ok(await billing.ResumeAsync(user, subscriptionId, ct))))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Cancels and restarts a subscription</summary>
public class SubscriptionCancelRestartEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = MaxioHttp.SHOPPER_SCHEME)] (int subscriptionId, HttpContext http, BillingService billing) =>
                MaxioHttp.AsShopper(http, async (user, ct) => Results.Ok(await billing.CancelAsync(user, subscriptionId, ct))))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = MaxioHttp.SHOPPER_SCHEME)] (int subscriptionId, HttpContext http, BillingService billing) =>
                MaxioHttp.AsShopper(http, async (user, ct) => Results.Ok(await billing.RestartAsync(user, subscriptionId, ct))))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Switches a subscription to another plan</summary>
public class SubscriptionSwitchEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = MaxioHttp.SHOPPER_SCHEME)] (int subscriptionId, SwitchPlanRequest request, HttpContext http, BillingService billing) =>
                MaxioHttp.AsShopper(http, async (user, ct) => Results.Ok(await billing.SwitchAsync(user, subscriptionId, request.PlanHandle, ct))))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Metered usage on one day</summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = MaxioHttp.SHOPPER_SCHEME)] (int subscriptionId, string? date, HttpContext http, BillingService billing) =>
                MaxioHttp.AsShopper(http, async (user, ct) => Results.Ok(await billing.UsageForDayAsync(user, subscriptionId, date, ct))))
            .Produces<UsageDayResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Staff: adds a plan</summary>
public class AdminCreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = MaxioHttp.SHOPPER_SCHEME)]
            (CreatePlanRequest request, HttpContext http, BillingService billing) =>
                MaxioHttp.Run(http, async ct =>
                {
                    var plan = await billing.CreatePlanAsync(request.Name, request.MonthlyPrice, request.BrandId, request.Brand, ct);
                    return Results.Created($"api/plans", plan);
                }))
            .Produces<PlanDto>(StatusCodes.Status201Created)
            .WithTags("SubscriptionAdminEndpoints");
    }
}

/// <summary>Staff: prices a plan in another currency</summary>
public class AdminCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = MaxioHttp.SHOPPER_SCHEME)]
            (int planId, CurrencyPriceRequest request, HttpContext http, BillingService billing) =>
                MaxioHttp.Run(http, async ct => Results.Ok(await billing.SetCurrencyPriceAsync(planId, request.Currency, request.Price, ct))))
            .Produces<CurrencyPriceDto>()
            .WithTags("SubscriptionAdminEndpoints");
    }
}

/// <summary>Staff: sets the date a subscriber is next billed</summary>
public class AdminNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = MaxioHttp.SHOPPER_SCHEME)]
            (int subscriptionId, NextBillingDateRequest request, HttpContext http, BillingService billing) =>
                MaxioHttp.Run(http, async ct => Results.Ok(await billing.SetNextBillingDateAsync(subscriptionId, request.Date, ct))))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionAdminEndpoints");
    }
}

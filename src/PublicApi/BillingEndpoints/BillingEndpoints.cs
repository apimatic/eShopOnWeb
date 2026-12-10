using System;
using System.Globalization;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;
using Admin = BlazorShared.Authorization.Constants.Roles;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

internal static class BillingHttp
{
    /// <summary>Total budget for one HTTP request across all its Maxio calls.</summary>
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);

    public static async Task<IResult> RunAsync(HttpContext http, Func<CancellationToken, Task<IResult>> action)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return await action(cts.Token);
        }
        catch (BillingException ex)
        {
            return Fail(ex.Status, ex.Message);
        }
        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
        {
            return Fail(504, "The billing system did not answer in time.");
        }
    }

    public static IResult Fail(int status, string message) =>
        Results.Json(new { statusCode = status, message }, statusCode: status);

    public static string UserName(HttpContext http) =>
        http.User.FindFirst(ClaimTypes.Name)?.Value ?? throw new BillingException(401, "The token carries no user name.");
}

/// <summary>Lists the plans a shopper can subscribe to.</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, BillingService billing) =>
                BillingHttp.RunAsync(http, async ct => Results.Ok(await billing.ListPlansAsync(ct))))
            .Produces<ListPlansResponse>().WithTags("BillingEndpoints");
}

public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (SubscribeRequest request, HttpContext http, BillingService billing) =>
                BillingHttp.RunAsync(http, async ct =>
                {
                    var sub = await billing.SubscribeAsync(BillingHttp.UserName(http), request.PlanHandle, ct);
                    return Results.Created($"api/subscriptions/{sub.Id}", sub);
                }))
            .Produces<SubscriptionDto>(201).WithTags("BillingEndpoints");
}

public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (int subscriptionId, HttpContext http, BillingService billing) =>
                BillingHttp.RunAsync(http, async ct => Results.Ok(await billing.GetAsync(BillingHttp.UserName(http), subscriptionId, ct))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

public class PauseSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (int subscriptionId, HttpContext http, BillingService billing) =>
                BillingHttp.RunAsync(http, async ct => Results.Ok(await billing.PauseAsync(BillingHttp.UserName(http), subscriptionId, ct))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

public class ResumeSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (int subscriptionId, HttpContext http, BillingService billing) =>
                BillingHttp.RunAsync(http, async ct => Results.Ok(await billing.ResumeAsync(BillingHttp.UserName(http), subscriptionId, ct))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (int subscriptionId, HttpContext http, BillingService billing) =>
                BillingHttp.RunAsync(http, async ct => Results.Ok(await billing.CancelAsync(BillingHttp.UserName(http), subscriptionId, ct))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

public class RestartSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (int subscriptionId, HttpContext http, BillingService billing) =>
                BillingHttp.RunAsync(http, async ct => Results.Ok(await billing.RestartAsync(BillingHttp.UserName(http), subscriptionId, ct))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (int subscriptionId, SwitchPlanRequest request, HttpContext http, BillingService billing) =>
                BillingHttp.RunAsync(http, async ct => Results.Ok(await billing.SwitchAsync(BillingHttp.UserName(http), subscriptionId, request.PlanHandle, ct))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (int subscriptionId, string? date, HttpContext http, BillingService billing) =>
                BillingHttp.RunAsync(http, async ct =>
                {
                    if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                        return BillingHttp.Fail(400, "date is required and must look like YYYY-MM-DD.");
                    return Results.Ok(await billing.UsageAsync(BillingHttp.UserName(http), subscriptionId, day, ct));
                }))
            .Produces<UsageDayResponse>().WithTags("BillingEndpoints");
}

public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/admin/plans",
            [Authorize(Roles = Admin.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (CreatePlanRequest request, HttpContext http, BillingService billing) =>
                BillingHttp.RunAsync(http, async ct => Results.Created("api/plans", await billing.CreatePlanAsync(request, ct))))
            .Produces<PlanDto>(201).WithTags("BillingEndpoints");
}

public class CreateCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = Admin.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (int planId, CurrencyPriceRequest request, HttpContext http, BillingService billing) =>
                BillingHttp.RunAsync(http, async ct => Results.Created("api/plans", await billing.AddCurrencyPriceAsync(planId, request, ct))))
            .Produces<CurrencyPriceDto>(201).WithTags("BillingEndpoints");
}

public class SetNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = Admin.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (int subscriptionId, NextBillingDateRequest request, HttpContext http, BillingService billing) =>
                BillingHttp.RunAsync(http, async ct =>
                {
                    if (request.Date is null) return BillingHttp.Fail(400, "date is required (YYYY-MM-DD).");
                    return Results.Ok(await billing.SetNextBillingDateAsync(subscriptionId, request.Date.Value, ct));
                }))
            .Produces<NextBillingDateResponse>().WithTags("BillingEndpoints");
}

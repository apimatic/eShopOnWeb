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

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record SubscribeRequest(string? PlanHandle);
public record SwitchPlanRequest(string? PlanHandle);
public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, int? BrandId, string? Description);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? Date);

internal static class BillingHttp
{
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);

    /// <summary>Runs a handler under a 45 s budget and turns BillingException into a 4xx/5xx with a reason.</summary>
    public static async Task<IResult> Run(HttpContext http, Func<CancellationToken, Task<object>> work, int successStatus = 200)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        cts.CancelAfter(Budget);
        try
        {
            var result = await work(cts.Token);
            return successStatus == 200 ? Results.Ok(result) : Results.Json(result, statusCode: successStatus);
        }
        catch (BillingException e)
        {
            return Error(e.Status, e.Message);
        }
        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
        {
            return Error(504, "The billing provider did not answer in time.");
        }
    }

    public static IResult Error(int status, string message) =>
        Results.Json(new { statusCode = status, message }, statusCode: status);

    public static string Caller(HttpContext http) =>
        http.User.FindFirst(ClaimTypes.Name)?.Value
        ?? throw new BillingException(401, "The token carries no user name.");
}

/// <summary>Shopper-facing billing endpoints (any signed-in user).</summary>
public class ShopperBillingEndpoints : IEndpoint
{
    private const string JWT = JwtBearerDefaults.AuthenticationScheme;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = JWT)] (HttpContext http, BillingService s) =>
                BillingHttp.Run(http, async ct => await s.ListPlans(ct)))
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JWT)] (SubscribeRequest request, HttpContext http, BillingService s) =>
                BillingHttp.Run(http, async ct => await s.Subscribe(BillingHttp.Caller(http), request.PlanHandle, ct), 201))
            .WithTags("BillingEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = JWT)] (int subscriptionId, HttpContext http, BillingService s) =>
                BillingHttp.Run(http, async ct => await s.GetSubscription(BillingHttp.Caller(http), subscriptionId, ct)))
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = JWT)] (int subscriptionId, HttpContext http, BillingService s) =>
                BillingHttp.Run(http, async ct => await s.Pause(BillingHttp.Caller(http), subscriptionId, ct)))
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = JWT)] (int subscriptionId, HttpContext http, BillingService s) =>
                BillingHttp.Run(http, async ct => await s.Resume(BillingHttp.Caller(http), subscriptionId, ct)))
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = JWT)] (int subscriptionId, HttpContext http, BillingService s) =>
                BillingHttp.Run(http, async ct => await s.Cancel(BillingHttp.Caller(http), subscriptionId, ct)))
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = JWT)] (int subscriptionId, HttpContext http, BillingService s) =>
                BillingHttp.Run(http, async ct => await s.Restart(BillingHttp.Caller(http), subscriptionId, ct)))
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JWT)] (int subscriptionId, SwitchPlanRequest request, HttpContext http, BillingService s) =>
                BillingHttp.Run(http, async ct => await s.Switch(BillingHttp.Caller(http), subscriptionId, request.PlanHandle, ct)))
            .WithTags("BillingEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = JWT)] (int subscriptionId, string? date, HttpContext http, BillingService s) =>
            {
                if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                    return Task.FromResult(BillingHttp.Error(400, "date is required in the form YYYY-MM-DD."));
                return BillingHttp.Run(http, async ct => await s.Usage(BillingHttp.Caller(http), subscriptionId, day, ct));
            })
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Staff-only billing endpoints (administrator role).</summary>
public class AdminBillingEndpoints : IEndpoint
{
    private const string JWT = JwtBearerDefaults.AuthenticationScheme;
    private const string ADMIN = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = ADMIN, AuthenticationSchemes = JWT)] (CreatePlanRequest request, HttpContext http, BillingService s) =>
                BillingHttp.Run(http, async ct => await s.CreatePlan(request.Name, request.MonthlyPrice, request.BrandId, request.Description, ct), 201))
            .WithTags("BillingEndpoints");

        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = ADMIN, AuthenticationSchemes = JWT)] (int planId, CurrencyPriceRequest request, HttpContext http, BillingService s) =>
                BillingHttp.Run(http, async ct => await s.AddCurrencyPrice(planId, request.Currency, request.Price, ct), 201))
            .WithTags("BillingEndpoints");

        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = ADMIN, AuthenticationSchemes = JWT)] (int subscriptionId, NextBillingDateRequest request, HttpContext http, BillingService s) =>
                BillingHttp.Run(http, async ct => await s.SetNextBillingDate(subscriptionId, request.Date, ct)))
            .WithTags("BillingEndpoints");
    }
}

using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record SubscribeRequest(string? PlanHandle);
public record SwitchRequest(string? PlanHandle);
public record AddPlanRequest(string? Name, decimal? MonthlyPrice, string? Brand);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? Date);

internal static class BillingHttp
{
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);

    public static string UserName(ClaimsPrincipal user) =>
        user.FindFirst(ClaimTypes.Name)?.Value ?? throw new BillingException(401, "The token carries no user name.");

    /// <summary>Runs one request under a 60 s budget and turns a BillingException into a 4xx/5xx with a reason.</summary>
    public static async Task<IResult> Run(CancellationToken requestAborted, Func<CancellationToken, Task<object>> work, int successStatus = 200)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        try
        {
            var result = await work(cts.Token);
            return successStatus == 201 ? Results.Json(result, statusCode: 201) : Results.Ok(result);
        }
        catch (BillingException ex)
        {
            return Fail(ex.StatusCode, ex.Message);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            return Fail(504, "The billing system did not answer in time.");
        }
    }

    public static IResult Fail(int status, string message) =>
        Results.Json(new ErrorDetails { StatusCode = status, Message = message }, statusCode: status);
}

public class ShopperBillingEndpoints : IEndpoint
{
    private const string Jwt = JwtBearerDefaults.AuthenticationScheme;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = Jwt)] (MaxioBillingService svc, CancellationToken ct) =>
                BillingHttp.Run(ct, async t => await svc.ListPlans(t)))
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = Jwt)] (SubscribeRequest request, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                BillingHttp.Run(ct, async t => await svc.Subscribe(BillingHttp.UserName(user), request?.PlanHandle, t), 201))
            .WithTags("BillingEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = Jwt)] (int subscriptionId, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                BillingHttp.Run(ct, async t => await svc.Get(BillingHttp.UserName(user), subscriptionId, t)))
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = Jwt)] (int subscriptionId, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                BillingHttp.Run(ct, async t => await svc.Pause(BillingHttp.UserName(user), subscriptionId, t)))
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = Jwt)] (int subscriptionId, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                BillingHttp.Run(ct, async t => await svc.Resume(BillingHttp.UserName(user), subscriptionId, t)))
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = Jwt)] (int subscriptionId, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                BillingHttp.Run(ct, async t => await svc.Cancel(BillingHttp.UserName(user), subscriptionId, t)))
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = Jwt)] (int subscriptionId, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                BillingHttp.Run(ct, async t => await svc.Restart(BillingHttp.UserName(user), subscriptionId, t)))
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = Jwt)] (int subscriptionId, SwitchRequest request, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                BillingHttp.Run(ct, async t => await svc.Switch(BillingHttp.UserName(user), subscriptionId, request?.PlanHandle, t)))
            .WithTags("BillingEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = Jwt)] (int subscriptionId, string? date, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                BillingHttp.Run(ct, async t => await svc.Usage(BillingHttp.UserName(user), subscriptionId, date, t)))
            .WithTags("BillingEndpoints");
    }
}

public class AdminBillingEndpoints : IEndpoint
{
    private const string Jwt = JwtBearerDefaults.AuthenticationScheme;
    private const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = Admins, AuthenticationSchemes = Jwt)] (AddPlanRequest request, MaxioBillingService svc, CancellationToken ct) =>
                BillingHttp.Run(ct, async t => await svc.AddPlan(request?.Name, request?.MonthlyPrice, request?.Brand, t), 201))
            .WithTags("BillingEndpoints");

        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = Admins, AuthenticationSchemes = Jwt)] (int planId, CurrencyPriceRequest request, MaxioBillingService svc, CancellationToken ct) =>
                BillingHttp.Run(ct, async t => await svc.AddCurrencyPrice(planId, request?.Currency, request?.Price, t), 201))
            .WithTags("BillingEndpoints");

        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = Admins, AuthenticationSchemes = Jwt)] (int subscriptionId, NextBillingDateRequest request, MaxioBillingService svc, CancellationToken ct) =>
                BillingHttp.Run(ct, async t => await svc.SetNextBillingDate(subscriptionId, request?.Date, t)))
            .WithTags("BillingEndpoints");
    }
}

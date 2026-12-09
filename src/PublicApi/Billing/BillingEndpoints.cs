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

public record PlanHandleRequest(string? PlanHandle);
public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, string? Brand, int? BrandId);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? Date);

internal static class BillingHttp
{
    public const string SHOPPER = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>The caller's identity always comes from the JWT name claim.</summary>
    public static string? Username(ClaimsPrincipal user) => user.FindFirstValue(ClaimTypes.Name) ?? user.Identity?.Name;

    public static async Task<IResult> Run(ClaimsPrincipal? user, Func<string, Task<object>> action, int successStatus = 200)
    {
        string username = "";
        if (user is not null)
        {
            var name = Username(user);
            if (string.IsNullOrWhiteSpace(name)) return Error(401, "The token carries no user identity.");
            username = name;
        }
        return await Run(() => action(username), successStatus);
    }

    public static async Task<IResult> Run(Func<Task<object>> action, int successStatus = 200)
    {
        try
        {
            var result = await action();
            return successStatus == 201 ? Results.Json(result, statusCode: 201) : Results.Ok(result);
        }
        catch (BillingException ex)
        {
            return Error(ex.Status, ex.Message);
        }
    }

    public static IResult Error(int status, string message) =>
        Results.Json(new { statusCode = status, message }, statusCode: status);
}

public class PlansListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = BillingHttp.SHOPPER)] async (ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                await BillingHttp.Run(user, async _ => await svc.ListPlans(ct)))
            .Produces<PlansResponse>().WithTags("BillingEndpoints");
    }
}

public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = BillingHttp.SHOPPER)] async (PlanHandleRequest request, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                await BillingHttp.Run(user, async u => await svc.Subscribe(u, request.PlanHandle, ct), 201))
            .Produces<SubscriptionDto>(201).WithTags("BillingEndpoints");
    }
}

public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}",
            [Authorize(AuthenticationSchemes = BillingHttp.SHOPPER)] async (string subscriptionId, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                !int.TryParse(subscriptionId, out var id) ? BillingHttp.Error(404, "Subscription not found.")
                    : await BillingHttp.Run(user, async u => await svc.GetSubscription(u, id, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

public class PauseSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/pause",
            [Authorize(AuthenticationSchemes = BillingHttp.SHOPPER)] async (string subscriptionId, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                !int.TryParse(subscriptionId, out var id) ? BillingHttp.Error(404, "Subscription not found.")
                    : await BillingHttp.Run(user, async u => await svc.Pause(u, id, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

public class ResumeSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/resume",
            [Authorize(AuthenticationSchemes = BillingHttp.SHOPPER)] async (string subscriptionId, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                !int.TryParse(subscriptionId, out var id) ? BillingHttp.Error(404, "Subscription not found.")
                    : await BillingHttp.Run(user, async u => await svc.Resume(u, id, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = BillingHttp.SHOPPER)] async (string subscriptionId, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                !int.TryParse(subscriptionId, out var id) ? BillingHttp.Error(404, "Subscription not found.")
                    : await BillingHttp.Run(user, async u => await svc.Cancel(u, id, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

public class RestartSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/restart",
            [Authorize(AuthenticationSchemes = BillingHttp.SHOPPER)] async (string subscriptionId, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                !int.TryParse(subscriptionId, out var id) ? BillingHttp.Error(404, "Subscription not found.")
                    : await BillingHttp.Run(user, async u => await svc.Restart(u, id, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

public class SwitchSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = BillingHttp.SHOPPER)] async (string subscriptionId, PlanHandleRequest request, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                !int.TryParse(subscriptionId, out var id) ? BillingHttp.Error(404, "Subscription not found.")
                    : await BillingHttp.Run(user, async u => await svc.Switch(u, id, request.PlanHandle, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}/usage",
            [Authorize(AuthenticationSchemes = BillingHttp.SHOPPER)] async (string subscriptionId, string? date, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                !int.TryParse(subscriptionId, out var id) ? BillingHttp.Error(404, "Subscription not found.")
                    : await BillingHttp.Run(user, async u => await svc.UsageForDay(u, id, date, ct)))
            .Produces<DayUsageResponse>().WithTags("BillingEndpoints");
    }
}

public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = BillingHttp.SHOPPER)] async (CreatePlanRequest request, MaxioBillingService svc, CancellationToken ct) =>
                await BillingHttp.Run(async () => await svc.CreatePlan(request.Name, request.MonthlyPrice, request.Brand, request.BrandId, ct), 201))
            .Produces<AdminPlanDto>(201).WithTags("BillingEndpoints");
    }
}

public class CurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = BillingHttp.SHOPPER)] async (string planId, CurrencyPriceRequest request, MaxioBillingService svc, CancellationToken ct) =>
                !int.TryParse(planId, out var id) ? BillingHttp.Error(404, "Plan not found.")
                    : await BillingHttp.Run(async () => await svc.SetCurrencyPrice(id, request.Currency, request.Price, ct)))
            .Produces<CurrencyPriceDto>().WithTags("BillingEndpoints");
    }
}

public class NextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = BillingHttp.SHOPPER)] async (string subscriptionId, NextBillingDateRequest request, MaxioBillingService svc, CancellationToken ct) =>
                !int.TryParse(subscriptionId, out var id) ? BillingHttp.Error(404, "Subscription not found.")
                    : await BillingHttp.Run(async () => await svc.SetNextBillingDate(id, request.Date, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

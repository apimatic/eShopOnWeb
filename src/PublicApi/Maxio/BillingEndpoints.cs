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

namespace Microsoft.eShopWeb.PublicApi.Maxio;

internal static class BillingResults
{
    public const string Jwt = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>Runs a billing operation and turns its refusals into a 4xx/5xx answer with a reason.</summary>
    public static async Task<IResult> Run(MaxioBillingService svc, CancellationToken ct, Func<CancellationToken, Task<IResult>> op)
    {
        try
        {
            return await svc.Run(ct, op);
        }
        catch (BillingException ex)
        {
            return Results.Json(new { error = ex.Message }, statusCode: ex.Status);
        }
    }

    public static IResult Bad(string message, int status = 400) => Results.Json(new { error = message }, statusCode: status);

    public static string? Caller(ClaimsPrincipal user) => user.Identity?.IsAuthenticated == true && !string.IsNullOrWhiteSpace(user.Identity.Name) ? user.Identity.Name : null;
}

public record SubscribeRequest(string? PlanHandle);
public record SwitchPlanRequest(string? PlanHandle);
public record CreatePlanRequest(string? Name, decimal? Price, string? Brand);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? Date);

/// <summary>Lists the plans a shopper can subscribe to.</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = BillingResults.Jwt)] async (MaxioBillingService svc, CancellationToken ct) =>
                await BillingResults.Run(svc, ct, async c => Results.Ok(await svc.ListPlans(c))))
            .Produces<PlanDto[]>().WithTags("SubscriptionEndpoints");
    }
}

public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = BillingResults.Jwt)] async (SubscribeRequest request, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
            {
                var caller = BillingResults.Caller(user);
                if (caller is null) return Results.Unauthorized();
                if (string.IsNullOrWhiteSpace(request?.PlanHandle)) return BillingResults.Bad("planHandle is required.");
                return await BillingResults.Run(svc, ct, async c => Results.Ok(await svc.Subscribe(caller, request.PlanHandle.Trim(), c)));
            })
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");
    }
}

public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = BillingResults.Jwt)] async (int subscriptionId, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
            {
                var caller = BillingResults.Caller(user);
                if (caller is null) return Results.Unauthorized();
                return await BillingResults.Run(svc, ct, async c => Results.Ok(await svc.Get(caller, subscriptionId, c)));
            })
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");
    }
}

public class PauseSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = BillingResults.Jwt)] async (int subscriptionId, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
            {
                var caller = BillingResults.Caller(user);
                if (caller is null) return Results.Unauthorized();
                return await BillingResults.Run(svc, ct, async c => Results.Ok(await svc.Pause(caller, subscriptionId, c)));
            })
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");
    }
}

public class ResumeSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = BillingResults.Jwt)] async (int subscriptionId, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
            {
                var caller = BillingResults.Caller(user);
                if (caller is null) return Results.Unauthorized();
                return await BillingResults.Run(svc, ct, async c => Results.Ok(await svc.Resume(caller, subscriptionId, c)));
            })
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");
    }
}

public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = BillingResults.Jwt)] async (int subscriptionId, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
            {
                var caller = BillingResults.Caller(user);
                if (caller is null) return Results.Unauthorized();
                return await BillingResults.Run(svc, ct, async c => Results.Ok(await svc.Cancel(caller, subscriptionId, c)));
            })
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");
    }
}

public class RestartSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = BillingResults.Jwt)] async (int subscriptionId, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
            {
                var caller = BillingResults.Caller(user);
                if (caller is null) return Results.Unauthorized();
                return await BillingResults.Run(svc, ct, async c => Results.Ok(await svc.Restart(caller, subscriptionId, c)));
            })
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");
    }
}

public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = BillingResults.Jwt)] async (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
            {
                var caller = BillingResults.Caller(user);
                if (caller is null) return Results.Unauthorized();
                if (string.IsNullOrWhiteSpace(request?.PlanHandle)) return BillingResults.Bad("planHandle is required.");
                return await BillingResults.Run(svc, ct, async c => Results.Ok(await svc.Switch(caller, subscriptionId, request.PlanHandle.Trim(), c)));
            })
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");
    }
}

public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = BillingResults.Jwt)] async (int subscriptionId, string? date, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
            {
                var caller = BillingResults.Caller(user);
                if (caller is null) return Results.Unauthorized();
                if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                    return BillingResults.Bad("date is required and must be formatted YYYY-MM-DD.");
                return await BillingResults.Run(svc, ct, async c => Results.Ok(await svc.UsageForDay(caller, subscriptionId, day, c)));
            })
            .Produces<UsageDto>().WithTags("SubscriptionEndpoints");
    }
}

public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = BillingResults.Jwt)] async (CreatePlanRequest request, MaxioBillingService svc, CancellationToken ct) =>
            {
                if (string.IsNullOrWhiteSpace(request?.Name)) return BillingResults.Bad("name is required.");
                if (request.Price is null || request.Price < 0) return BillingResults.Bad("price is required and must not be negative.");
                if (string.IsNullOrWhiteSpace(request.Brand)) return BillingResults.Bad("brand is required.");
                return await BillingResults.Run(svc, ct, async c =>
                {
                    var plan = await svc.CreatePlan(request.Name, request.Price.Value, request.Brand, c);
                    return Results.Created($"api/plans/{plan.Handle}", plan);
                });
            })
            .Produces<PlanDto>(StatusCodes.Status201Created).WithTags("SubscriptionEndpoints");
    }
}

public class AddCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = BillingResults.Jwt)] async (int planId, CurrencyPriceRequest request, MaxioBillingService svc, CancellationToken ct) =>
            {
                if (string.IsNullOrWhiteSpace(request?.Currency) || request.Currency.Trim().Length != 3) return BillingResults.Bad("currency is required (ISO code, e.g. EUR).");
                if (request.Price is null || request.Price < 0) return BillingResults.Bad("price is required and must not be negative.");
                return await BillingResults.Run(svc, ct, async c => Results.Ok(await svc.AddCurrencyPrice(planId, request.Currency, request.Price.Value, c)));
            })
            .WithTags("SubscriptionEndpoints");
    }
}

public class SetNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = BillingResults.Jwt)] async (int subscriptionId, NextBillingDateRequest request, MaxioBillingService svc, CancellationToken ct) =>
            {
                if (!DateTime.TryParseExact(request?.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                    return BillingResults.Bad("date is required and must be formatted YYYY-MM-DD.");
                if (day.Date <= DateTime.UtcNow.Date) return BillingResults.Bad("date must be in the future.");
                return await BillingResults.Run(svc, ct, async c => Results.Ok(await svc.SetNextBillingDate(subscriptionId, day, c)));
            })
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");
    }
}

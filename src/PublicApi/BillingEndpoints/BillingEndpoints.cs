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
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public class SubscribeRequest { public string? PlanHandle { get; set; } }
public class SwitchPlanRequest { public string? PlanHandle { get; set; } }
public class CreatePlanRequest { public string? Name { get; set; } public decimal MonthlyPrice { get; set; } public int BrandId { get; set; } }
public class CurrencyPriceRequest { public string? Currency { get; set; } public decimal Price { get; set; } }
public class NextBillingDateRequest { public DateOnly? Date { get; set; } }

internal static class Caller
{
    /// <summary>The caller's identity comes from the JWT only.</summary>
    public static string Name(ClaimsPrincipal user)
        => user.FindFirstValue(ClaimTypes.Name) ?? user.Identity?.Name
           ?? throw new BillingException(401, "The token carries no user name.");

    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
}

public class PlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = Caller.Scheme)] async (BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.ListPlans(ct)))
            .Produces<PlanListDto>().WithTags("BillingEndpoints");
    }
}

public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = Caller.Scheme)] async (SubscribeRequest request, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
            {
                var name = Caller.Name(user);
                var sub = await billing.Subscribe(name, request.PlanHandle ?? "", ct);
                var dto = await billing.ToDto(sub, ct);
                return Results.Created($"api/subscriptions/{dto.Id}", dto);
            })
            .Produces<SubscriptionDto>(StatusCodes.Status201Created).WithTags("BillingEndpoints");
    }
}

public class SubscriptionGetEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = Caller.Scheme)] async (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
            {
                var sub = await billing.LoadOwned(subscriptionId, Caller.Name(user), ct);
                return Results.Ok(await billing.ToDto(sub, ct));
            })
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

public class SubscriptionActionEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        Map(app, "pause", (b, id, u, ct) => b.Pause(id, u, ct));
        Map(app, "resume", (b, id, u, ct) => b.Resume(id, u, ct));
        Map(app, "cancel", (b, id, u, ct) => b.Cancel(id, u, ct));
        Map(app, "restart", (b, id, u, ct) => b.Restart(id, u, ct));

        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = Caller.Scheme)] async (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
            {
                var sub = await billing.Switch(subscriptionId, Caller.Name(user), request.PlanHandle ?? "", ct);
                return Results.Ok(await billing.ToDto(sub, ct));
            })
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }

    private static void Map(IEndpointRouteBuilder app, string action,
        Func<BillingService, int, string, CancellationToken, Task<MaxioAdvancedBilling.Models.Subscription>> run)
    {
        app.MapPost($"api/subscriptions/{{subscriptionId:int}}/{action}",
            [Authorize(AuthenticationSchemes = Caller.Scheme)] async (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
            {
                var sub = await run(billing, subscriptionId, Caller.Name(user), ct);
                return Results.Ok(await billing.ToDto(sub, ct));
            })
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = Caller.Scheme)] async (int subscriptionId, string? date, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
            {
                if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                    throw new BillingException(400, "Query parameter 'date' is required in the form YYYY-MM-DD.");
                return Results.Ok(await billing.UsageForDay(subscriptionId, Caller.Name(user), day, ct));
            })
            .Produces<UsageDto>().WithTags("BillingEndpoints");
    }
}

public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = Caller.Admins, AuthenticationSchemes = Caller.Scheme)] async (CreatePlanRequest request, BillingService billing, CancellationToken ct) =>
            {
                var plan = await billing.CreatePlan(request.Name, request.MonthlyPrice, request.BrandId, ct);
                var dto = billing.ToDto(plan, await billing.PrimaryCurrency(ct));
                return Results.Created("api/plans", dto);
            })
            .Produces<PlanDto>(StatusCodes.Status201Created).WithTags("BillingEndpoints");
    }
}

public class CurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = Caller.Admins, AuthenticationSchemes = Caller.Scheme)] async (int planId, CurrencyPriceRequest request, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.SetCurrencyPrice(planId, request.Currency, request.Price, ct)))
            .Produces<CurrencyPriceDto>().WithTags("BillingEndpoints");
    }
}

public class NextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = Caller.Admins, AuthenticationSchemes = Caller.Scheme)] async (int subscriptionId, NextBillingDateRequest request, BillingService billing, CancellationToken ct) =>
            {
                if (request.Date is not { } date) throw new BillingException(400, "A date (YYYY-MM-DD) is required.");
                var sub = await billing.SetNextBillingDate(subscriptionId, date, ct);
                return Results.Ok(await billing.ToDto(sub, ct));
            })
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

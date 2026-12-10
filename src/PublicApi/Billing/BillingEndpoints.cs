using System;
using System.Collections.Generic;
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

internal static class Billing
{
    public const string SHOPPER = JwtBearerDefaults.AuthenticationScheme;
    public const string ADMIN_ROLE = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    /// <summary>Runs a handler; refusals and Maxio failures become a 4xx/5xx JSON answer with a reason.</summary>
    public static async Task<IResult> Handle(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (BillingException ex)
        {
            return Results.Json(new { statusCode = ex.StatusCode, message = ex.Message }, statusCode: ex.StatusCode);
        }
    }

    public static string User(ClaimsPrincipal principal) =>
        principal.Identity?.Name is { Length: > 0 } name
            ? name
            : throw new BillingException(401, "The token carries no user name.");
}

public record PlanHandleRequest(string? PlanHandle);

public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
                [Authorize(AuthenticationSchemes = Billing.SHOPPER)] (MaxioBillingService svc, CancellationToken ct) =>
                    Billing.Handle(async () =>
                    {
                        var (plans, truncated) = await svc.ListPlansAsync(ct);
                        return Results.Ok(new { plans, truncated });
                    }))
            .WithTags("BillingEndpoints");
    }
}

public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
                [Authorize(AuthenticationSchemes = Billing.SHOPPER)]
                (PlanHandleRequest request, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                    Billing.Handle(async () =>
                    {
                        var sub = await svc.SubscribeAsync(Billing.User(user), request.PlanHandle, ct);
                        return Results.Created($"api/subscriptions/{sub.SubscriptionId}", sub);
                    }))
            .WithTags("BillingEndpoints");
    }
}

public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}",
                [Authorize(AuthenticationSchemes = Billing.SHOPPER)]
                (int subscriptionId, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                    Billing.Handle(async () => Results.Ok(await svc.GetSubscriptionAsync(Billing.User(user), subscriptionId, ct))))
            .WithTags("BillingEndpoints");
    }
}

public class PauseSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
                [Authorize(AuthenticationSchemes = Billing.SHOPPER)]
                (int subscriptionId, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                    Billing.Handle(async () => Results.Ok(await svc.PauseAsync(Billing.User(user), subscriptionId, ct))))
            .WithTags("BillingEndpoints");
    }
}

public class ResumeSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
                [Authorize(AuthenticationSchemes = Billing.SHOPPER)]
                (int subscriptionId, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                    Billing.Handle(async () => Results.Ok(await svc.ResumeAsync(Billing.User(user), subscriptionId, ct))))
            .WithTags("BillingEndpoints");
    }
}

public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
                [Authorize(AuthenticationSchemes = Billing.SHOPPER)]
                (int subscriptionId, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                    Billing.Handle(async () => Results.Ok(await svc.CancelAsync(Billing.User(user), subscriptionId, ct))))
            .WithTags("BillingEndpoints");
    }
}

public class RestartSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
                [Authorize(AuthenticationSchemes = Billing.SHOPPER)]
                (int subscriptionId, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                    Billing.Handle(async () => Results.Ok(await svc.RestartAsync(Billing.User(user), subscriptionId, ct))))
            .WithTags("BillingEndpoints");
    }
}

public class SwitchSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
                [Authorize(AuthenticationSchemes = Billing.SHOPPER)]
                (int subscriptionId, PlanHandleRequest request, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                    Billing.Handle(async () =>
                        Results.Ok(await svc.SwitchAsync(Billing.User(user), subscriptionId, request.PlanHandle, ct))))
            .WithTags("BillingEndpoints");
    }
}

public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
                [Authorize(AuthenticationSchemes = Billing.SHOPPER)]
                (int subscriptionId, string? date, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                    Billing.Handle(async () =>
                    {
                        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                        {
                            throw new BillingException(400, "date is required, formatted YYYY-MM-DD.");
                        }

                        var (_, components) = await svc.GetUsageAsync(Billing.User(user), subscriptionId, day, ct);
                        return Results.Ok(new { subscriptionId, date = day.ToString("yyyy-MM-dd"), components });
                    }))
            .WithTags("BillingEndpoints");
    }
}

public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, int? BrandId, string? Description);

public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
                [Authorize(Roles = Billing.ADMIN_ROLE, AuthenticationSchemes = Billing.SHOPPER)]
                (CreatePlanRequest request, MaxioBillingService svc, CancellationToken ct) =>
                    Billing.Handle(async () =>
                    {
                        if (request.MonthlyPrice == null) throw new BillingException(400, "monthlyPrice is required.");
                        if (request.BrandId == null) throw new BillingException(400, "brandId is required.");
                        var plan = await svc.CreatePlanAsync(request.Name, request.MonthlyPrice.Value, request.BrandId.Value,
                            request.Description, ct);
                        return Results.Created($"api/plans", plan);
                    }))
            .WithTags("BillingEndpoints");
    }
}

public record CurrencyPriceRequest(string? Currency, decimal? Price);

public class CurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
                [Authorize(Roles = Billing.ADMIN_ROLE, AuthenticationSchemes = Billing.SHOPPER)]
                (int planId, CurrencyPriceRequest request, MaxioBillingService svc, CancellationToken ct) =>
                    Billing.Handle(async () =>
                    {
                        if (request.Price == null) throw new BillingException(400, "price is required.");
                        var (currency, price) = await svc.SetCurrencyPriceAsync(planId, request.Currency, request.Price.Value, ct);
                        return Results.Ok(new { planId, currency, price });
                    }))
            .WithTags("BillingEndpoints");
    }
}

public record NextBillingDateRequest(string? Date);

public class NextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
                [Authorize(Roles = Billing.ADMIN_ROLE, AuthenticationSchemes = Billing.SHOPPER)]
                (int subscriptionId, NextBillingDateRequest request, MaxioBillingService svc, CancellationToken ct) =>
                    Billing.Handle(async () =>
                    {
                        if (!DateOnly.TryParseExact(request.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                        {
                            throw new BillingException(400, "date is required, formatted YYYY-MM-DD.");
                        }

                        return Results.Ok(await svc.SetNextBillingDateAsync(subscriptionId, day, ct));
                    }))
            .WithTags("BillingEndpoints");
    }
}

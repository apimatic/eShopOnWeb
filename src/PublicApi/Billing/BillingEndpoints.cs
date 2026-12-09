using System;
using System.Globalization;
using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal static class BillingAuth
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    /// <summary>The caller is the JWT name claim, normalised so one shopper is one Maxio customer.</summary>
    public static string Caller(ClaimsPrincipal user)
    {
        var name = user.Identity?.Name ?? user.FindFirst(ClaimTypes.Name)?.Value;
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new BillingException(401, "The token carries no user name.");
        }

        return name.Trim().ToLowerInvariant();
    }

    public static string Required(string? value, string field)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new BillingException(400, $"{field} is required.");
        }

        return value.Trim();
    }

    public static DateOnly ParseDate(string? value, string field)
    {
        if (!DateOnly.TryParseExact(value?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            throw new BillingException(400, $"{field} must be a date in the form YYYY-MM-DD.");
        }

        return date;
    }
}

/// <summary>List the plans a shopper can subscribe to (the billing provider's own product list).</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (MaxioBillingService billing, CancellationToken ct)
                => Results.Ok(await billing.ListPlansAsync(ct)))
            .Produces<ListPlansResponse>().WithTags("BillingEndpoints");
    }
}

public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (SubscribeRequest request, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
            {
                var caller = BillingAuth.Caller(user);
                var handle = BillingAuth.Required(request.PlanHandle, "planHandle");
                var sub = await billing.SubscribeAsync(caller, handle, ct);
                return Results.Created($"api/subscriptions/{sub.Id}", sub);
            })
            .Produces<SubscriptionDto>(StatusCodes.Status201Created).WithTags("BillingEndpoints");
    }
}

public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct)
                => Results.Ok(await billing.GetSubscriptionAsync(BillingAuth.Caller(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

public class PauseSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct)
                => Results.Ok(await billing.PauseAsync(BillingAuth.Caller(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

public class ResumeSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct)
                => Results.Ok(await billing.ResumeAsync(BillingAuth.Caller(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct)
                => Results.Ok(await billing.CancelAsync(BillingAuth.Caller(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

public class RestartSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct)
                => Results.Ok(await billing.RestartAsync(BillingAuth.Caller(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
            {
                var caller = BillingAuth.Caller(user);
                var handle = BillingAuth.Required(request.PlanHandle, "planHandle");
                return Results.Ok(await billing.SwitchPlanAsync(caller, subscriptionId, handle, ct));
            })
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, string? date, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
            {
                var caller = BillingAuth.Caller(user);
                var day = BillingAuth.ParseDate(date, "date");
                return Results.Ok(await billing.UsageForDayAsync(caller, subscriptionId, day, ct));
            })
            .Produces<SubscriptionUsageResponse>().WithTags("BillingEndpoints");
    }
}

public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BillingAuth.Admins, AuthenticationSchemes = BillingAuth.Scheme)] async (CreatePlanRequest request, MaxioBillingService billing, CancellationToken ct) =>
            {
                var name = BillingAuth.Required(request.Name, "name");
                var brand = BillingAuth.Required(request.Brand, "brand");
                if (request.MonthlyPrice is not { } price || price < 0 || decimal.Round(price, 2) != price)
                {
                    throw new BillingException(400, "monthlyPrice must be a non-negative amount with at most two decimal places.");
                }

                var plan = await billing.CreatePlanAsync(name, price, brand, ct);
                return Results.Created("api/plans", plan);
            })
            .Produces<PlanDto>(StatusCodes.Status201Created).WithTags("BillingEndpoints");
    }
}

public class CreateCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = BillingAuth.Admins, AuthenticationSchemes = BillingAuth.Scheme)] async (int planId, CurrencyPriceRequest request, MaxioBillingService billing, CancellationToken ct) =>
            {
                var currency = BillingAuth.Required(request.Currency, "currency");
                if (request.Price is not { } price || price < 0 || decimal.Truncate(price) != price || price > int.MaxValue)
                {
                    throw new BillingException(400, "price must be a whole non-negative number.");
                }

                return Results.Ok(await billing.AddCurrencyPriceAsync(planId, currency, (int)price, ct));
            })
            .Produces<CurrencyPriceDto>().WithTags("BillingEndpoints");
    }
}

public class SetNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = BillingAuth.Admins, AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, NextBillingDateRequest request, MaxioBillingService billing, CancellationToken ct) =>
            {
                var date = BillingAuth.ParseDate(request.Date, "date");
                return Results.Ok(await billing.SetNextBillingDateAsync(subscriptionId, date, ct));
            })
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

using System;
using System.Globalization;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using BlazorShared.Authorization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public record SubscribeRequest(string? PlanHandle);
public record SwitchPlanRequest(string? PlanHandle);
public record CreatePlanRequest(string? Name, decimal MonthlyPrice, int BrandId);
public record CurrencyPriceRequest(string? Currency, decimal Price);
public record NextBillingDateRequest(string? Date);

internal static class Caller
{
    public const string SCHEME = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>The caller's identity comes only from the JWT.</summary>
    public static string User(ClaimsPrincipal principal) =>
        principal.FindFirstValue(ClaimTypes.Name) ?? throw new BillingException(401, "The token carries no user identity.");

    public static DateOnly ParseDate(string? s, string field) =>
        DateOnly.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            ? d : throw BillingException.BadRequest($"{field} must be a date in the form YYYY-MM-DD.");
}

/// <summary>Lists the plans a shopper can subscribe to</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = Caller.SCHEME)] async (MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(await billing.ListPlansAsync(ct)))
            .Produces<PlanListResult>().WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Subscribes the signed-in shopper to a plan, with no card details</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = Caller.SCHEME)] async (SubscribeRequest request, ClaimsPrincipal principal,
                MaxioBilling billing, UserManager<ApplicationUser> users, CancellationToken ct) =>
            {
                var user = Caller.User(principal);
                var account = await users.FindByNameAsync(user);
                // Maxio needs an email for the customer: the account's, else the user name when it is one.
                var email = !string.IsNullOrWhiteSpace(account?.Email) ? account!.Email!
                    : user.Contains('@') ? user : $"{user}@users.eshoponweb.invalid";
                var sub = await billing.SubscribeAsync(user, email, request.PlanHandle, ct);
                return Results.Created($"api/subscriptions/{sub.Id}", sub);
            })
            .Produces<SubscriptionDto>(StatusCodes.Status201Created).WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Shows one of the shopper's subscriptions</summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = Caller.SCHEME)] async (int subscriptionId, ClaimsPrincipal principal,
                MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(await billing.GetAsync(Caller.User(principal), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Pause, resume, cancel, restart and switch the shopper's subscription</summary>
public class SubscriptionActionEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = Caller.SCHEME)] async (int subscriptionId, ClaimsPrincipal principal,
                MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(await billing.PauseAsync(Caller.User(principal), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = Caller.SCHEME)] async (int subscriptionId, ClaimsPrincipal principal,
                MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(await billing.ResumeAsync(Caller.User(principal), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = Caller.SCHEME)] async (int subscriptionId, ClaimsPrincipal principal,
                MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(await billing.CancelAsync(Caller.User(principal), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = Caller.SCHEME)] async (int subscriptionId, ClaimsPrincipal principal,
                MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(await billing.RestartAsync(Caller.User(principal), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = Caller.SCHEME)] async (int subscriptionId, SwitchPlanRequest request,
                ClaimsPrincipal principal, MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(await billing.SwitchAsync(Caller.User(principal), subscriptionId, request.PlanHandle, ct)))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Shows the metered usage of a subscription on one day</summary>
public class GetUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = Caller.SCHEME)] async (int subscriptionId, string? date, ClaimsPrincipal principal,
                MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(await billing.UsageAsync(Caller.User(principal), subscriptionId, Caller.ParseDate(date, "date"), ct)))
            .Produces<UsageResult>().WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Staff: add a plan under a catalog brand</summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = Caller.SCHEME)] async (CreatePlanRequest request,
                IRepository<CatalogBrand> brands, MaxioBilling billing, CancellationToken ct) =>
            {
                var brand = await brands.GetByIdAsync(request.BrandId, ct)
                    ?? throw BillingException.BadRequest($"Brand {request.BrandId} is not a brand in the catalog.");
                var plan = await billing.CreatePlanAsync(request.Name, request.MonthlyPrice, brand.Id, brand.Brand, ct);
                return Results.Created($"api/plans#{plan.Id}", plan);
            })
            .Produces<PlanDto>(StatusCodes.Status201Created).WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Staff: price a plan in another currency</summary>
public class CreateCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = Caller.SCHEME)] async (int planId,
                CurrencyPriceRequest request, MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(await billing.SetCurrencyPriceAsync(planId, request.Currency, request.Price, ct)))
            .Produces<CurrencyPriceDto>().WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Staff: set the date a subscriber is next billed</summary>
public class SetNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = Caller.SCHEME)] async (int subscriptionId,
                NextBillingDateRequest request, MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(await billing.SetNextBillingDateAsync(subscriptionId, Caller.ParseDate(request.Date, "date"), ct)))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");
    }
}

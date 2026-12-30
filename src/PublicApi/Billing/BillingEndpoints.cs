using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record SubscribeRequest(string? PlanHandle);

public record SwitchPlanRequest(string? PlanHandle);

public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, string? Brand);

public record CurrencyPriceRequest(string? Currency, decimal? Price);

public record NextBillingDateRequest(string? Date);

internal static class BillingAuth
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>The signed-in shopper, taken from the JWT's name claim.</summary>
    public static string UserName(ClaimsPrincipal user)
    {
        var name = user.FindFirstValue(ClaimTypes.Name) ?? user.Identity?.Name;
        return string.IsNullOrWhiteSpace(name)
            ? throw new BillingException(401, "The token carries no user name.")
            : name;
    }
}

/// <summary>Lists the plans a shopper can subscribe to.</summary>
public class PlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (BillingService billing) =>
                Results.Ok(await billing.ListPlans()))
            .Produces<PlansResult>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Everything a shopper does with their own subscriptions.</summary>
public class SubscriptionEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (SubscribeRequest request, ClaimsPrincipal user, BillingService billing) =>
            {
                var (subscription, created) = await billing.Subscribe(BillingAuth.UserName(user), request.PlanHandle);
                return created
                    ? Results.Created($"api/subscriptions/{subscription.Id}", subscription)
                    : Results.Ok(subscription);
            })
            .Produces<SubscriptionDto>(StatusCodes.Status201Created)
            .WithTags("BillingEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId}",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (string subscriptionId, ClaimsPrincipal user, BillingService billing) =>
                Results.Ok(await billing.Get(BillingAuth.UserName(user), subscriptionId)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId}/pause",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (string subscriptionId, ClaimsPrincipal user, BillingService billing) =>
                Results.Ok(await billing.Pause(BillingAuth.UserName(user), subscriptionId)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId}/resume",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (string subscriptionId, ClaimsPrincipal user, BillingService billing) =>
                Results.Ok(await billing.Resume(BillingAuth.UserName(user), subscriptionId)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (string subscriptionId, ClaimsPrincipal user, BillingService billing) =>
                Results.Ok(await billing.Cancel(BillingAuth.UserName(user), subscriptionId)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId}/restart",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (string subscriptionId, ClaimsPrincipal user, BillingService billing) =>
                Results.Ok(await billing.Restart(BillingAuth.UserName(user), subscriptionId)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (string subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, BillingService billing) =>
                Results.Ok(await billing.Switch(BillingAuth.UserName(user), subscriptionId, request.PlanHandle)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId}/usage",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (string subscriptionId, string? date, ClaimsPrincipal user, BillingService billing) =>
                Results.Ok(await billing.Usage(BillingAuth.UserName(user), subscriptionId, date)))
            .Produces<UsageDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Staff-only billing routes.</summary>
public class AdminBillingEndpoints : IEndpoint
{
    private const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = Admins, AuthenticationSchemes = BillingAuth.Scheme)] async (CreatePlanRequest request, BillingService billing, IReadRepository<CatalogBrand> brands) =>
            {
                var catalogBrands = (await brands.ListAsync()).Select(b => (b.Id, b.Brand)).ToList();
                var plan = await billing.CreatePlan(request.Name, request.MonthlyPrice, request.Brand, catalogBrands);
                return Results.Created($"api/plans/{plan.Handle}", plan);
            })
            .Produces<PlanDto>(StatusCodes.Status201Created)
            .WithTags("BillingEndpoints");

        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = Admins, AuthenticationSchemes = BillingAuth.Scheme)] async (string planId, CurrencyPriceRequest request, BillingService billing) =>
                Results.Ok(await billing.SetCurrencyPrice(planId, request.Currency, request.Price)))
            .Produces<CurrencyPriceDto>()
            .WithTags("BillingEndpoints");

        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
            [Authorize(Roles = Admins, AuthenticationSchemes = BillingAuth.Scheme)] async (string subscriptionId, NextBillingDateRequest request, BillingService billing) =>
                Results.Ok(await billing.SetNextBillingDate(subscriptionId, request.Date)))
            .Produces<NextBillingDateDto>()
            .WithTags("BillingEndpoints");
    }
}

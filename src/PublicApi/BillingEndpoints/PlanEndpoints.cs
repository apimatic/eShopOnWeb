using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

internal static class BillingAuth
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    /// <summary>The caller's identity comes from the JWT (the name claim the token service issues).</summary>
    public static string Caller(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.Name) ?? throw new BillingException(401, "The token carries no user name.");
}

/// <summary>Feature 1: list the plans a shopper can subscribe to.</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (BillingService billing, CancellationToken ct) =>
            {
                var (plans, truncated) = await billing.OfferedPlans(ct);
                return Results.Ok(new ListPlansResponse(plans, truncated));
            })
            .Produces<ListPlansResponse>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Feature 8: staff add a plan.</summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BillingAuth.Admins, AuthenticationSchemes = BillingAuth.Scheme)] async (CreatePlanRequest request, BillingService billing, CancellationToken ct) =>
            {
                var plan = await billing.CreatePlan(request, ct);
                return Results.Created($"api/plans#{plan.Handle}", plan);
            })
            .Produces<PlanDto>(StatusCodes.Status201Created)
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Feature 9: staff price a plan in another currency.</summary>
public class SetCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = BillingAuth.Admins, AuthenticationSchemes = BillingAuth.Scheme)] async (int planId, CurrencyPriceRequest request, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.SetCurrencyPrice(planId, request, ct)))
            .Produces<CurrencyPriceDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Feature 10: staff set the next billing date.</summary>
public class SetNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = BillingAuth.Admins, AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, NextBillingDateRequest request, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.SetNextBillingDate(subscriptionId, request.Date, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

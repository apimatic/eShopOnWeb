using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// Staff: adds a plan with a name, monthly price and catalog brand
/// </summary>
public class PlanCreateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (CreatePlanRequest request, BillingService billing, CancellationToken ct) =>
            {
                var plan = await billing.CreatePlan(request.Name, request.MonthlyPrice, request.BrandId, ct);
                return Results.Created("api/plans", new PlanResponse(request.CorrelationId()) { Plan = plan });
            })
            .Produces<PlanResponse>(StatusCodes.Status201Created)
            .WithTags("BillingEndpoints");
    }
}

/// <summary>
/// Staff: prices a plan in another currency
/// </summary>
public class PlanCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int planId, CreateCurrencyPriceRequest request, BillingService billing, CancellationToken ct) =>
            {
                var result = await billing.AddCurrencyPrice(planId, request.Currency, request.Price, ct);
                return Results.Created("api/plans", result);
            })
            .Produces<CurrencyPriceResponse>(StatusCodes.Status201Created)
            .WithTags("BillingEndpoints");
    }
}

/// <summary>
/// Staff: sets the date a subscriber is next billed
/// </summary>
public class NextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, SetNextBillingDateRequest request, BillingService billing, CancellationToken ct) =>
            {
                var dto = await billing.SetNextBillingDate(subscriptionId, request.Date, ct);
                return Results.Ok(new SubscriptionDetailResponse(request.CorrelationId()) { Subscription = dto });
            })
            .Produces<SubscriptionDetailResponse>()
            .WithTags("BillingEndpoints");
    }
}

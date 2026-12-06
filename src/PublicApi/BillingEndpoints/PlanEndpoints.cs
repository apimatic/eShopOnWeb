using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>GET /api/plans: the plans a signed-in shopper can subscribe to.</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (BillingService billing, CancellationToken ct) => Results.Ok(await billing.ListPlansAsync(ct)))
            .Produces<ListPlansResponse>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>POST /api/admin/plans: staff add a plan.</summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (CreatePlanRequest request, BillingService billing, CancellationToken ct) =>
            {
                var plan = await billing.CreatePlanAsync(request, ct);
                return Results.Created($"api/plans/{plan.Handle}", plan);
            })
            .Produces<PlanDto>(201)
            .WithTags("BillingEndpoints");
    }
}

/// <summary>POST /api/admin/plans/{planId}/currency-prices: staff price a plan in another currency.</summary>
public class AddCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (int planId, CurrencyPriceRequest request, BillingService billing, CancellationToken ct) =>
                Results.Created($"api/admin/plans/{planId}/currency-prices", await billing.AddCurrencyPriceAsync(planId, request, ct)))
            .Produces<CurrencyPriceDto>(201)
            .WithTags("BillingEndpoints");
    }
}

/// <summary>PUT /api/admin/subscriptions/{subscriptionId}/next-billing-date: staff set the next billing date.</summary>
public class SetNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (int subscriptionId, NextBillingDateRequest request, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.SetNextBillingDateAsync(subscriptionId, request, ct)))
            .Produces<NextBillingDateDto>()
            .WithTags("BillingEndpoints");
    }
}

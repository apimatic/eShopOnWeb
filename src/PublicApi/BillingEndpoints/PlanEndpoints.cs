using System;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, int? BrandId);

public record CurrencyPriceRequest(string? Currency, decimal? Price);

public record SetNextBillingDateRequest(string? NextBillingDate);

/// <summary>Lists the plans a shopper can subscribe to.</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                (MaxioBillingService billing, CancellationToken ct) => BillingResults.Run(() => billing.ListPlansAsync(ct)))
            .Produces<PlansResult>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Staff add a plan.</summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
                [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                (CreatePlanRequest request, MaxioBillingService billing, CancellationToken ct) =>
                    BillingResults.Run(() => billing.CreatePlanAsync(request.Name, request.MonthlyPrice, request.BrandId, ct),
                        plan => Results.Created($"api/plans/{plan.Handle}", plan)))
            .Produces<PlanDto>(201)
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Staff price a plan in another currency.</summary>
public class AddCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId}/currency-prices",
                [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                (int planId, CurrencyPriceRequest request, MaxioBillingService billing, CancellationToken ct) =>
                    BillingResults.Run(() => billing.AddCurrencyPriceAsync(planId, request.Currency, request.Price, ct),
                        price => Results.Created($"api/admin/plans/{planId}/currency-prices/{price.Currency}", price)))
            .Produces<CurrencyPriceDto>(201)
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Staff set the date a subscriber is next billed.</summary>
public class SetNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
                [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                (int subscriptionId, SetNextBillingDateRequest request, MaxioBillingService billing, CancellationToken ct) =>
                    BillingResults.Run(() => billing.SetNextBillingDateAsync(subscriptionId, request.NextBillingDate, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

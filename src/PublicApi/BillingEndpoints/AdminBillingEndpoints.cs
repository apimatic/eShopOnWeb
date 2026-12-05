using System;
using System.Globalization;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public record AddPlanRequest(string? Name, decimal? Price, string? Brand);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? Date);

/// <summary>Staff add a plan.</summary>
public class AddPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
                [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                (AddPlanRequest request, MaxioBillingService billing, CancellationToken ct) =>
                {
                    var plan = await billing.AddPlanAsync(request.Name, request.Price, request.Brand, ct);
                    return Results.Created($"api/plans", plan);
                })
            .Produces<NewPlanDto>(201).WithTags("BillingEndpoints");
    }
}

/// <summary>Staff price a plan in another currency.</summary>
public class PlanCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
                [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                (int planId, CurrencyPriceRequest request, MaxioBillingService billing, CancellationToken ct) =>
                    Results.Ok(await billing.SetCurrencyPriceAsync(planId, request.Currency, request.Price, ct)))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Staff set the next billing date of a subscription.</summary>
public class NextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
                [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                (int subscriptionId, NextBillingDateRequest request, MaxioBillingService billing, CancellationToken ct) =>
                {
                    if (!DateOnly.TryParseExact(request.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                        throw new BillingException(400, "The date is required, formatted YYYY-MM-DD.");
                    return Results.Ok(await billing.SetNextBillingDateAsync(subscriptionId, date, ct));
                })
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

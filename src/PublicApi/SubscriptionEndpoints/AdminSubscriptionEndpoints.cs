using System;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, string? Brand);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(DateOnly? Date);

/// <summary>Staff-only plan and billing-date routes (Administrators role, as in CreateCatalogItemEndpoint).</summary>
public class AdminSubscriptionEndpoints : IEndpoint
{
    private const string Tag = "SubscriptionEndpoints";

    public void AddRoute(IEndpointRouteBuilder app)
    {
        var admin = new AuthorizeAttribute
        {
            Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS,
            AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme
        };

        app.MapPost("api/admin/plans", async (CreatePlanRequest request, MaxioBilling billing, CancellationToken ct) =>
            {
                var plan = await billing.CreatePlanAsync(request.Name, request.MonthlyPrice, request.Brand, ct);
                return Results.Created("api/plans", plan);
            })
            .RequireAuthorization(admin).WithTags(Tag);

        app.MapPost("api/admin/plans/{planId:int}/currency-prices", async (int planId, CurrencyPriceRequest request, MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(await billing.SetCurrencyPriceAsync(planId, request.Currency, request.Price, ct)))
            .RequireAuthorization(admin).WithTags(Tag);

        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date", async (int subscriptionId, NextBillingDateRequest request, MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(await billing.SetNextBillingDateAsync(subscriptionId, request.Date, ct)))
            .RequireAuthorization(admin).WithTags(Tag);
    }
}

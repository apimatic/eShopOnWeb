using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// Staff-only billing endpoints (administrator role from the JWT).
/// </summary>
public class AdminEndpoints : IEndpoint
{
    private const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    private const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    private const string Tag = "BillingAdminEndpoints";

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = Admins, AuthenticationSchemes = Scheme)] async (CreatePlanRequest request, BillingService billing, IReadRepository<CatalogBrand> brands, CancellationToken ct) =>
            {
                var plan = await billing.CreatePlan(request, brands, ct);
                return Results.Created($"api/plans", plan);
            })
            .Produces<PlanDto>(StatusCodes.Status201Created).WithTags(Tag);

        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = Admins, AuthenticationSchemes = Scheme)] async (int planId, CurrencyPriceRequest request, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.SetCurrencyPrice(planId, request, ct)))
            .Produces<CurrencyPriceDto>().WithTags(Tag);

        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = Admins, AuthenticationSchemes = Scheme)] async (int subscriptionId, NextBillingDateRequest request, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.SetNextBillingDate(subscriptionId, request.Date, ct)))
            .Produces<NextBillingDateResponse>().WithTags(Tag);
    }
}

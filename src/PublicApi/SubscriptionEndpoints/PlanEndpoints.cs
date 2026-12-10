using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Plans: shopper listing (GET /api/plans) and staff features (/api/admin/...).</summary>
public class PlanEndpoints : IEndpoint
{
    private const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    private const string Jwt = JwtBearerDefaults.AuthenticationScheme;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = Jwt)] async (MaxioBillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.ListPlans(ct)))
            .Produces<ListPlansResponse>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/admin/plans",
            [Authorize(Roles = Admins, AuthenticationSchemes = Jwt)] async (CreatePlanRequest request, MaxioBillingService svc, CancellationToken ct) =>
                Results.Created("api/plans", await svc.CreatePlan(request, ct)))
            .Produces<PlanDto>(StatusCodes.Status201Created).WithTags("SubscriptionEndpoints");

        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = Admins, AuthenticationSchemes = Jwt)] async (int planId, CurrencyPriceRequest request, MaxioBillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.AddCurrencyPrice(planId, request, ct)))
            .WithTags("SubscriptionEndpoints");

        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
            [Authorize(Roles = Admins, AuthenticationSchemes = Jwt)] async (int subscriptionId, NextBillingDateRequest request, MaxioBillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.SetNextBillingDate(subscriptionId, request.Date, ct)))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");
    }
}

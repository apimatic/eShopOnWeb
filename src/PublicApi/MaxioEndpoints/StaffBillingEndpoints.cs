using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.MaxioEndpoints;

/// <summary>
/// Plan and subscription administration for staff (the administrator role).
/// </summary>
public class StaffBillingEndpoints : IEndpoint
{
    private const string Tag = "AdminBillingEndpoints";

    public void AddRoute(IEndpointRouteBuilder app)
    {
        const string roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
        const string scheme = JwtBearerDefaults.AuthenticationScheme;

        app.MapPost("api/admin/plans",
            [Authorize(Roles = roles, AuthenticationSchemes = scheme)] async (CreatePlanRequest request, MaxioBillingService billing, CancellationToken ct) =>
            {
                var plan = await billing.CreatePlan(request, ct);
                return Results.Created("api/plans", plan);
            })
            .Produces<PlanDto>(StatusCodes.Status201Created).WithTags(Tag);

        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = roles, AuthenticationSchemes = scheme)] async (int planId, CurrencyPriceRequest request, MaxioBillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.SetCurrencyPrice(planId, request, ct)))
            .Produces<PlanCurrencyPricesResponse>().WithTags(Tag);

        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = roles, AuthenticationSchemes = scheme)] async (int subscriptionId, NextBillingDateRequest request, MaxioBillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.SetNextBillingDate(subscriptionId, request, ct)))
            .Produces<SubscriptionDto>().WithTags(Tag);
    }
}

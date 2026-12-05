using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;
using static Microsoft.eShopWeb.PublicApi.BillingEndpoints.BillingEndpointSupport;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>Staff: add a plan with a name, monthly price and catalog brand</summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (ClaimsPrincipal user, CreatePlanRequest request, BillingService billing, CancellationToken ct) =>
                RunAsync(user, false, async _ =>
                {
                    var plan = await billing.CreatePlanAsync(request, ct);
                    return Results.Created("api/plans", plan);
                }))
            .Produces<PlanDto>(201).WithTags(ADMIN_TAG);
    }
}

/// <summary>Staff: price a plan in another currency</summary>
public class AddCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (ClaimsPrincipal user, int planId, CurrencyPriceRequest request, BillingService billing, CancellationToken ct) =>
                RunAsync(user, false, async _ => Results.Ok(await billing.AddCurrencyPriceAsync(planId, request, ct))))
            .Produces<CurrencyPriceResponse>().WithTags(ADMIN_TAG);
    }
}

/// <summary>Staff: set the date a subscriber is next billed</summary>
public class SetNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (ClaimsPrincipal user, int subscriptionId, NextBillingDateRequest request, BillingService billing, CancellationToken ct) =>
                RunAsync(user, false, async _ => Results.Ok(await billing.SetNextBillingDateAsync(subscriptionId, request.Date, ct))))
            .Produces<NextBillingDateResponse>().WithTags(ADMIN_TAG);
    }
}

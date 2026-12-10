using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.MaxioEndpoints;

/// <summary>Staff add a plan.</summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (CreatePlanRequest request, MaxioGateway gateway) => MaxioEndpointHelpers.RunAsync(async () =>
                Results.Created("api/plans", await gateway.CreatePlanAsync(request))))
            .Produces<PlanDto>(201)
            .WithTags("BillingAdminEndpoints");
    }
}

/// <summary>Staff price a plan in another currency.</summary>
public class CreateCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (int planId, CurrencyPriceRequest request, MaxioGateway gateway) => MaxioEndpointHelpers.RunAsync(async () =>
                Results.Created($"api/admin/plans/{planId}/currency-prices", await gateway.AddCurrencyPriceAsync(planId, request))))
            .Produces<CurrencyPriceDto>(201)
            .WithTags("BillingAdminEndpoints");
    }
}

/// <summary>Staff set the date a subscriber is next billed.</summary>
public class SetNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (int subscriptionId, NextBillingDateRequest request, MaxioGateway gateway) => MaxioEndpointHelpers.RunAsync(async () =>
                Results.Ok(await gateway.SetNextBillingDateAsync(subscriptionId, request.Date))))
            .Produces<SubscriptionDto>()
            .WithTags("BillingAdminEndpoints");
    }
}

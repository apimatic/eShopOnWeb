using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>Staff (administrator role) billing endpoints.</summary>
public class AdminBillingEndpoints : IEndpoint
{
    private const string TAG = "BillingEndpoints";
    private const string ADMIN = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    private const string JWT = JwtBearerDefaults.AuthenticationScheme;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = ADMIN, AuthenticationSchemes = JWT)] (CreatePlanRequest request, HttpContext http, MaxioBillingService svc) =>
                BillingEndpointSupport.RunAsync(http, async () =>
                {
                    if (request is null) return BillingEndpointSupport.Error(400, "A request body is required.");
                    var plan = await svc.CreatePlan(request, http.RequestAborted);
                    return Results.Created($"api/plans/{plan.Id}", plan);
                }))
            .Produces<PlanDto>(201).WithTags(TAG);

        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = ADMIN, AuthenticationSchemes = JWT)] (int planId, CurrencyPriceRequest request, HttpContext http, MaxioBillingService svc) =>
                BillingEndpointSupport.RunAsync(http, async () =>
                {
                    if (request is null) return BillingEndpointSupport.Error(400, "A request body is required.");
                    var dto = await svc.AddCurrencyPrice(planId, request, http.RequestAborted);
                    return Results.Created($"api/admin/plans/{planId}/currency-prices/{dto.Currency}", dto);
                }))
            .Produces<CurrencyPriceDto>(201).WithTags(TAG);

        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = ADMIN, AuthenticationSchemes = JWT)] (int subscriptionId, NextBillingDateRequest request, HttpContext http, MaxioBillingService svc) =>
                BillingEndpointSupport.RunAsync(http, async () =>
                {
                    if (!BillingEndpointSupport.TryParseDate(request?.Date, out var date))
                        return BillingEndpointSupport.Error(400, "date is required, as YYYY-MM-DD.");
                    return Results.Ok(await svc.SetNextBillingDate(subscriptionId, date, http.RequestAborted));
                }))
            .Produces<SubscriptionDto>().WithTags(TAG);
    }
}

using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.AdminBillingEndpoints;

public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, string? Brand);

public record CurrencyPriceRequest(string? Currency, decimal? Price);

public record NextBillingDateRequest(string? Date);

/// <summary>
/// Staff (administrator role) billing endpoints
/// </summary>
public class AdminBillingEndpoints : IEndpoint
{
    private const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    private const string Jwt = JwtBearerDefaults.AuthenticationScheme;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
                [Authorize(Roles = Admins, AuthenticationSchemes = Jwt)] async
                    (CreatePlanRequest request, BillingService billing, CancellationToken ct) =>
                    Results.Ok(await billing.CreatePlanAsync(request.Name, request.MonthlyPrice, request.Brand, ct)))
            .Produces<PlanView>().WithTags("AdminBillingEndpoints");

        app.MapPost("api/admin/plans/{planId}/currency-prices",
                [Authorize(Roles = Admins, AuthenticationSchemes = Jwt)] async
                    (int planId, CurrencyPriceRequest request, BillingService billing, CancellationToken ct) =>
                    Results.Ok(await billing.AddCurrencyPriceAsync(planId, request.Currency, request.Price, ct)))
            .Produces<CurrencyPriceView>().WithTags("AdminBillingEndpoints");

        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
                [Authorize(Roles = Admins, AuthenticationSchemes = Jwt)] async
                    (int subscriptionId, NextBillingDateRequest request, BillingService billing, CancellationToken ct) =>
                    Results.Ok(await billing.SetNextBillingDateAsync(subscriptionId, request.Date, ct)))
            .Produces<NextBillingView>().WithTags("AdminBillingEndpoints");
    }
}

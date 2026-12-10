using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, int? BrandId, string? Brand);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? Date);

/// <summary>Staff-only billing features: the administrator role from the JWT.</summary>
public class AdminBillingEndpoints : IEndpoint
{
    private const string ADMIN = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    private const string JWT = JwtBearerDefaults.AuthenticationScheme;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = ADMIN, AuthenticationSchemes = JWT)] (CreatePlanRequest request, MaxioBillingService billing, CancellationToken ct) => SubscriptionEndpoints.Run(async () =>
            {
                var plan = await billing.CreatePlanAsync(request.Name, request.MonthlyPrice, request.BrandId, request.Brand, ct);
                return Results.Created($"api/admin/plans/{plan.Id}", plan);
            }))
            .Produces<PlanDto>(StatusCodes.Status201Created).WithTags("AdminBillingEndpoints");

        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = ADMIN, AuthenticationSchemes = JWT)] (int planId, CurrencyPriceRequest request, MaxioBillingService billing, CancellationToken ct) => SubscriptionEndpoints.Run(async () =>
                Results.Created($"api/admin/plans/{planId}", await billing.AddCurrencyPriceAsync(planId, request.Currency, request.Price, ct))))
            .Produces<CurrencyPriceDto>(StatusCodes.Status201Created).WithTags("AdminBillingEndpoints");

        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = ADMIN, AuthenticationSchemes = JWT)] (int subscriptionId, NextBillingDateRequest request, MaxioBillingService billing, CancellationToken ct) => SubscriptionEndpoints.Run(async () =>
                Results.Ok(await billing.SetNextBillingDateAsync(subscriptionId, request.Date, ct))))
            .Produces<SubscriptionDto>().WithTags("AdminBillingEndpoints");
    }
}

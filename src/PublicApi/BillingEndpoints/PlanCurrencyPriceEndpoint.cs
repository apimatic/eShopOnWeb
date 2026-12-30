using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// Staff price a plan in another currency
/// </summary>
public class PlanCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int planId, CurrencyPriceRequest request, MaxioBillingService billing, CancellationToken ct) =>
            {
                var price = await billing.SetCurrencyPriceAsync(planId, request.Currency, request.Price, ct);
                return Results.Ok(new CurrencyPriceResponse(request.CorrelationId()) { PlanId = planId, CurrencyPrice = price });
            })
            .Produces<CurrencyPriceResponse>()
            .WithTags("BillingEndpoints");
    }
}

using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.MaxioBilling;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.MaxioBillingEndpoints;

/// <summary>
/// Staff price a plan in another currency.
/// </summary>
public class AdminPlanCurrencyPriceEndpoint
    : IEndpoint<IResult, int, CurrencyPriceRequest, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId}/currency-prices",
                [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS,
                    AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                (int planId, CurrencyPriceRequest request, MaxioBillingService billing) =>
                    await HandleAsync(planId, request, billing))
            .Produces<System.Collections.Generic.IReadOnlyList<CurrencyPriceDto>>()
            .WithTags("AdminPlanEndpoints");
    }

    public async Task<IResult> HandleAsync(
        int planId, CurrencyPriceRequest request, MaxioBillingService billing)
    {
        var priceInCents = request.PriceInCents
            ?? (int)Math.Round((request.Price ?? 0m) * 100m, MidpointRounding.AwayFromZero);
        var prices = await billing.AddCurrencyPriceAsync(
            planId, request.Currency, priceInCents, billing.RequestAborted);
        return Results.Ok(prices);
    }
}

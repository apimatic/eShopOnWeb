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
/// Prices a plan in another currency (staff)
/// </summary>
public class CreateCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int planId, CurrencyPriceRequestBody request, BillingService billing, CancellationToken ct) => await HandleAsync(planId, request, billing, ct))
            .Produces<CurrencyPriceDto>()
            .WithTags("AdminPlanEndpoints");
    }

    public async Task<IResult> HandleAsync(int planId, CurrencyPriceRequestBody request, BillingService billing, CancellationToken ct)
    {
        return Results.Ok(await billing.SetCurrencyPrice(planId, request.Currency, request.Price, ct));
    }
}

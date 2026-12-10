using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// Staff: price a plan in another currency
/// </summary>
public class CreateCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int planId, CurrencyPriceRequest request, IBillingService billing, CancellationToken ct) =>
                await BillingEndpointSupport.ExecuteAsync(async () => request is null || string.IsNullOrWhiteSpace(request.Currency) || request.Price is null ? BillingEndpointSupport.Problem(400, "currency and price are required.") : Results.Json(await billing.AddCurrencyPriceAsync(planId, request.Currency, request.Price.Value, ct), statusCode: 201)))
           .Produces<CurrencyPriceDto>()
           .WithTags("BillingEndpoints");
    }
}

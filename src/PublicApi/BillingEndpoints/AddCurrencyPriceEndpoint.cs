using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;
/// <summary>Prices a plan in another currency (staff)</summary>
public class AddCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = BillingEndpointExtensions.Scheme)] async (int planId, CurrencyPriceRequest request, MaxioBillingService svc, CancellationToken ct) =>
                await HandleAsync(planId, request, svc, ct))
            .Produces<object>(StatusCodes.Status201Created)
            .WithTags("BillingEndpoints");
    }

    public async Task<IResult> HandleAsync(int planId, CurrencyPriceRequest request, MaxioBillingService svc, CancellationToken ct) =>
        Results.Created($"api/admin/plans/{planId}/currency-prices", new { currencyPrices = await svc.AddCurrencyPriceAsync(planId, request.Currency, request.Price, ct) });
}


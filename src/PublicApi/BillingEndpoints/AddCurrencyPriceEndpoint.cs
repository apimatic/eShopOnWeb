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
/// Staff: prices a plan in another currency
/// </summary>
public class AddCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int planId, CurrencyPriceRequest request, MaxioBillingService service, CancellationToken ct) =>
            {
                var response = new CurrencyPriceResponse(System.Guid.NewGuid());
                response.CurrencyPrice = await service.AddCurrencyPriceAsync(planId, request.Currency, request.Price, ct);
                return Results.Ok(response);
            })
            .Produces<CurrencyPriceResponse>(200)
            .WithTags("BillingEndpoints");
    }
}

using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// Staff: prices a plan in another currency
/// </summary>
public class CreateCurrencyPriceEndpoint : IEndpoint<IResult, int, CurrencyPriceRequest, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int planId, CurrencyPriceRequest request, HttpContext http) =>
            {
                return await HandleAsync(planId, request, http);
            })
            .Produces<CurrencyPriceDto>()
            .WithTags("BillingEndpoints");
    }

    public async Task<IResult> HandleAsync(int planId, CurrencyPriceRequest request, HttpContext http)
    {
        var billing = http.RequestServices.GetRequiredService<MaxioBillingService>();
        var (price, created) = await billing.BoundedAsync(ct => billing.SetCurrencyPriceAsync(planId, request.Currency, request.Price, ct), http.RequestAborted);
        return created ? Results.Created($"api/admin/plans/{planId}/currency-prices", price) : Results.Ok(price);
    }
}

using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Staff price a plan in another currency.
/// </summary>
public class AdminCurrencyPriceEndpoint : IEndpoint<IResult, CurrencyPriceRequest, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS,
                AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int planId, CurrencyPriceRequest request, MaxioBillingService service) =>
            {
                request.PlanId = planId;
                return await HandleAsync(request, service);
            })
            .Produces<CurrencyPriceDto>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CurrencyPriceRequest request, MaxioBillingService service)
    {
        try
        {
            var price = request.PriceInCents is int cents ? cents / 100m : request.Price;
            return Results.Ok(await service.AddCurrencyPriceAsync(
                request.PlanId, request.Currency, price));
        }
        catch (BillingException ex)
        {
            return ApiResults.Failure(ex);
        }
    }
}

using System.Security.Claims;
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
public class SetCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int planId, SetCurrencyPriceRequest request, BillingService billing) =>
            {
                var result = await billing.SetCurrencyPriceAsync(planId, request.Currency, request.Price);
                return Results.Ok(result);
            })
            .Produces<CurrencyPriceView>()
            .WithTags("BillingEndpoints");
    }
}

public record SetCurrencyPriceRequest(string? Currency, decimal? Price);

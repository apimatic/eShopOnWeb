using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.AdminEndpoints;

public class CurrencyPriceRequest : BaseRequest
{
    public string? Currency { get; set; }
    public decimal Price { get; set; }
}

/// <summary>
/// Prices a plan in another currency (staff only)
/// </summary>
public class PlanCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int planId, CurrencyPriceRequest request, MaxioBilling billing, CancellationToken ct) =>
            {
                return await BillingEndpointHelpers.Run(async () =>
                {
                    if (string.IsNullOrWhiteSpace(request?.Currency) || request.Currency.Trim().Length != 3)
                        return BillingEndpointHelpers.Refuse(400, "currency is required, as a three-letter code.");
                    if (request.Price <= 0) return BillingEndpointHelpers.Refuse(400, "price must be greater than zero.");
                    var result = await billing.SetCurrencyPriceAsync(planId, request.Currency, request.Price, ct);
                    return result.Created ? Results.Created($"api/admin/plans/{planId}/currency-prices", result) : Results.Ok(result);
                });
            })
            .Produces<CurrencyPriceView>()
            .WithTags("AdminEndpoints");
    }
}

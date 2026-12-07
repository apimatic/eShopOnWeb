using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public class SetPlanCurrencyPriceRequest : BaseRequest
{
    public string? Currency { get; set; }
    public decimal? Price { get; set; }
}

/// <summary>
/// Prices a plan in another currency
/// </summary>
public class SetPlanCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int planId, SetPlanCurrencyPriceRequest request, IMaxioBillingService billing, CancellationToken ct) =>
                await MaxioEndpointSupport.RunAsync(async () =>
                {
                    if (string.IsNullOrWhiteSpace(request.Currency))
                        return MaxioEndpointSupport.Fail(400, "A currency is required.");
                    if (request.Price is null)
                        return MaxioEndpointSupport.Fail(400, "A price is required.");
                    return Results.Ok(await billing.SetCurrencyPriceAsync(planId, request.Currency, request.Price.Value, ct));
                }))
            .Produces<CurrencyPriceDto>()
            .WithTags(MaxioEndpointSupport.Tag);
    }
}

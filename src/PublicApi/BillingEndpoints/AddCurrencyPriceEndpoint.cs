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
public class AddCurrencyPriceEndpoint : IEndpoint<IResult, int, CurrencyPriceRequest, MaxioBilling>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int planId, CurrencyPriceRequest request, MaxioBilling b) =>
            {
                return await HandleAsync(planId, request, b);
            })
            .Produces<CurrencyPriceDto>()
            .WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(int planId, CurrencyPriceRequest request, MaxioBilling b) =>
        b.RunAsync(async () =>
        {
            var result = await b.AddCurrencyPriceAsync(planId, request);
            return Results.Ok(result);
        });
}

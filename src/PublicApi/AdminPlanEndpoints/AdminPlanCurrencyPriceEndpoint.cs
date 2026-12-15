using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.AdminPlanEndpoints;

/// <summary>
/// Staff price a plan in another currency.
/// </summary>
public class AdminPlanCurrencyPriceEndpoint : IEndpoint<IResult, SetCurrencyPriceRequest, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS,
                AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int planId, SetCurrencyPriceRequest request, MaxioBillingService billing, CancellationToken cancellationToken) =>
            {
                request.PlanId = planId;
                return await HandleAsync(request, billing, cancellationToken);
            })
            .Produces<CurrencyPriceResponse>()
            .WithTags("AdminPlanEndpoints");
    }

    public Task<IResult> HandleAsync(SetCurrencyPriceRequest request, MaxioBillingService billing) =>
        HandleAsync(request, billing, CancellationToken.None);

    public async Task<IResult> HandleAsync(
        SetCurrencyPriceRequest request,
        MaxioBillingService billing,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Currency))
        {
            return Results.BadRequest(new { message = "A currency is required." });
        }

        if (request.Price < 0)
        {
            return Results.BadRequest(new { message = "The price cannot be negative." });
        }

        try
        {
            var currencyPrice = await billing.SetCurrencyPriceAsync(
                request.PlanId,
                request.Currency,
                request.Price,
                cancellationToken);
            return Results.Ok(new CurrencyPriceResponse { CurrencyPrice = currencyPrice });
        }
        catch (MaxioApiException ex)
        {
            return MaxioEndpointResults.FromException(ex);
        }
    }
}

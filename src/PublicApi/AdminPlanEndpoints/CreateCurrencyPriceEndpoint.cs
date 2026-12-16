using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.AdminPlanEndpoints;

/// <summary>
/// Adds a price for a plan in another currency.
/// </summary>
public class CreateCurrencyPriceEndpoint : IEndpoint<IResult, PlanIdRequest>
{
    private readonly MaxioBillingService _billing;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public CreateCurrencyPriceEndpoint(MaxioBillingService billing, IHttpContextAccessor httpContextAccessor)
    {
        _billing = billing;
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int planId, CreateCurrencyPriceRequest request) =>
                await HandleAsync(new PlanIdRequest(planId, request)))
            .Produces<CurrencyPricesDto>()
            .WithTags("AdminPlanEndpoints");
    }

    public async Task<IResult> HandleAsync(PlanIdRequest request)
    {
        try
        {
            var idempotencyKey = BillingHttp.IdempotencyKey(_httpContextAccessor);
            var prices = await _billing.CreateCurrencyPriceAsync(
                request.PlanId,
                new CreateCurrencyPriceRequest
                {
                    Currency = request.Currency,
                    PriceInCents = request.PriceInCents,
                },
                idempotencyKey,
                BillingHttp.RequestAborted(_httpContextAccessor));

            return Results.Ok(prices);
        }
        catch (BillingException exception)
        {
            return BillingHttp.Problem(exception);
        }
    }
}

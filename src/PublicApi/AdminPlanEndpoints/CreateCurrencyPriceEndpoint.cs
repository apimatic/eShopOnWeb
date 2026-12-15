using System;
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
public class CreateCurrencyPriceEndpoint : IEndpoint<IResult, CreateCurrencyPriceRequest, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int planId, CreateCurrencyPriceRequest request, MaxioBillingService billing) =>
            {
                request.PlanId = planId;
                return await HandleAsync(request, billing);
            })
            .Produces<CreateCurrencyPriceResponse>()
            .WithTags("AdminPlanEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateCurrencyPriceRequest request, MaxioBillingService billing)
    {
        var priceInCents = request.Price.HasValue
            ? (int)decimal.Round(request.Price.Value * 100m, 0, MidpointRounding.AwayFromZero)
            : request.PriceInCents;

        var price = await billing.CreateCurrencyPriceAsync(
            request.PlanId, request.Currency, priceInCents, billing.RequestAborted);
        var response = new CreateCurrencyPriceResponse(request.CorrelationId())
        {
            CurrencyPrice = price
        };
        return Results.Ok(response);
    }
}

public class CreateCurrencyPriceRequest : BaseRequest
{
    public int PlanId { get; set; }
    public string Currency { get; set; }
    public int PriceInCents { get; set; }
    public decimal? Price { get; set; }
}

public class CreateCurrencyPriceResponse : BaseResponse
{
    public CreateCurrencyPriceResponse(Guid correlationId) : base(correlationId)
    {
    }

    public CreateCurrencyPriceResponse()
    {
    }

    public CurrencyPriceDto CurrencyPrice { get; set; }
}

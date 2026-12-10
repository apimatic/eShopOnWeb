using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentMethodEndpoints;

/// <summary>
/// Lists the caller's saved cards.
/// </summary>
public class ListPaymentMethodsEndpoint : IEndpoint<IResult, IPaymentService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public ListPaymentMethodsEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                async (IPaymentService paymentService) =>
                {
                    return await HandleAsync(paymentService);
                })
            .Produces<ListPaymentMethodsResponse>()
            .WithTags("PaymentMethodEndpoints");
    }

    public async Task<IResult> HandleAsync(IPaymentService paymentService)
    {
        var buyerId = EndpointIdentity.GetBuyerId(_httpContextAccessor);
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            return Results.Unauthorized();
        }

        var cards = await paymentService.GetSavedCardsAsync(
            buyerId,
            EndpointIdentity.GetCancellationToken(_httpContextAccessor));

        var response = new ListPaymentMethodsResponse();
        response.PaymentMethods.AddRange(cards.Select(card => new PaymentMethodResponse
        {
            PaymentMethodId = card.PaymentMethodId,
            Brand = card.Brand,
            Last4 = card.Last4,
            Expiry = card.Expiry
        }));

        return Results.Ok(response);
    }
}

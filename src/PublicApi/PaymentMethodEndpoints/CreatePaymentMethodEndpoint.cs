using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentMethodEndpoints;

public class CreatePaymentMethodEndpoint : IEndpoint<IResult, SavePaymentMethodRequest, IPaymentMethodService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SavePaymentMethodRequest request, HttpContext httpContext, IPaymentMethodService service) =>
            {
                request.OwnerId = PaymentEndpointHelpers.GetBuyerId(httpContext);
                return await HandleAsync(request, service);
            })
            .Produces<SavedPaymentMethodResult>(201)
            .WithTags("PaymentMethodEndpoints");
    }

    public async Task<IResult> HandleAsync(SavePaymentMethodRequest request, IPaymentMethodService service)
    {
        var card = request.ResolveCard();
        if (card is null)
        {
            throw new PaymentValidationException("Card details are required to save a payment method.");
        }

        var result = await service.SaveAsync(request.OwnerId, card, CancellationToken.None);
        return Results.Created($"api/payment-methods/{result.PaymentMethodId}", result);
    }
}

using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Services;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class CreatePaymentMethodEndpoint : IEndpoint<IResult, CreatePaymentMethodRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext httpContext, CreatePaymentMethodRequest request, PaymentService paymentService) =>
            {
                request.ShopperId = PaymentEndpointHelpers.GetShopperId(httpContext.User);
                return await HandleAsync(request, paymentService);
            })
            .Produces<PaymentMethodResponse>(StatusCodes.Status201Created)
            .WithTags("PaymentMethodEndpoints");
    }

    public async Task<IResult> HandleAsync(CreatePaymentMethodRequest request, PaymentService paymentService)
    {
        var card = request.Card != null
            ? PaymentEndpointHelpers.ParseCard(request.Card)
            : PaymentEndpointHelpers.ParseCard((CardDetailsInput)request);
        var saved = await paymentService.SavePaymentMethodAsync(request.ShopperId, card);
        var response = PaymentResponseMapper.ToResponse(saved);
        return Results.Created($"api/payment-methods/{saved.Id}", response);
    }
}

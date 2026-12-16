using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentMethodEndpoints;

public class SavePaymentMethodEndpoint : IEndpoint<IResult, HttpContext, IPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext httpContext, IPaymentService paymentService) =>
            {
                return await HandleAsync(httpContext, paymentService);
            })
            .Produces(StatusCodes.Status201Created)
            .WithTags("PaymentMethodEndpoints");
    }

    public async Task<IResult> HandleAsync(HttpContext httpContext, IPaymentService paymentService)
    {
        var body = await PaymentRequestReader.ReadBodyAsync(httpContext, httpContext.RequestAborted);
        var ownerId = PaymentRequestReader.GetUserName(httpContext);
        var card = PaymentRequestReader.ParseCard(body);
        if (card == null)
        {
            throw new PaymentOperationException(400, "Card details are required to save a payment method.");
        }

        var paymentMethod = await paymentService.SavePaymentMethodAsync(
            ownerId,
            card,
            httpContext.RequestAborted);

        return Results.Created(
            $"/api/payment-methods/{paymentMethod.Id}",
            PaymentResponseBuilder.PaymentMethod(paymentMethod));
    }
}

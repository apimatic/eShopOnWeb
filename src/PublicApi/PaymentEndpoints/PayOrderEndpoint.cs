using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class PayOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, HttpContext httpContext, IPaymentService paymentService, CancellationToken cancellationToken) =>
            {
                var buyerId = PaymentRequestParser.RequireUserName(httpContext);
                using var body = await PaymentRequestParser.ReadBodyAsync(httpContext, cancellationToken);
                var request = PaymentRequestParser.ParsePaymentRequest(body?.RootElement);
                var order = await paymentService.PayAsync(buyerId, orderId, request, cancellationToken);
                var payment = order.Payment;

                return Results.Ok(new
                {
                    orderId = order.OrderId,
                    status = order.Status,
                    paymentStatus = order.PaymentStatus,
                    fulfillmentStatus = order.FulfillmentStatus,
                    total = order.Total,
                    currency = order.Currency,
                    paypalOrderId = payment.PayPalOrderId,
                    authorizationId = payment.AuthorizationId,
                    authorizationStatus = payment.AuthorizationStatus,
                    authorizedAmount = payment.AuthorizationAmount,
                    amount = payment.AuthorizationAmount,
                    expiresAt = payment.AuthorizationExpiresAt,
                    paymentMethodType = payment.PaymentMethodType,
                    savedPaymentMethodId = payment.SavedPaymentMethodId,
                    payment,
                    order
                });
            })
            .Produces(StatusCodes.Status200OK)
            .WithTags("OrderPaymentEndpoints");
    }
}

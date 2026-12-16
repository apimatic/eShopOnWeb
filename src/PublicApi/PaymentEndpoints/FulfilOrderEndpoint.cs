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

public class FulfilOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/fulfil",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, IPaymentService paymentService, CancellationToken cancellationToken) =>
            {
                var order = await paymentService.FulfilAsync(orderId, cancellationToken);
                var payment = order.Payment;

                return Results.Ok(new
                {
                    orderId = order.OrderId,
                    status = order.Status,
                    paymentStatus = order.PaymentStatus,
                    fulfillmentStatus = order.FulfillmentStatus,
                    total = order.Total,
                    currency = order.Currency,
                    captureId = payment.CaptureId,
                    captureStatus = payment.CaptureStatus,
                    capturedAmount = payment.CapturedAmount,
                    captureAmount = payment.CapturedAmount,
                    paypalFee = payment.PayPalFee,
                    fee = payment.PayPalFee,
                    netAmount = payment.NetAmount,
                    net = payment.NetAmount,
                    authorizationId = payment.AuthorizationId,
                    authorizationStatus = payment.AuthorizationStatus,
                    reauthorized = payment.Reauthorized,
                    payment,
                    order
                });
            })
            .Produces(StatusCodes.Status200OK)
            .WithTags("OrderPaymentEndpoints");
    }
}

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

public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, HttpContext httpContext, IPaymentService paymentService, CancellationToken cancellationToken) =>
            {
                var buyerId = PaymentRequestParser.RequireUserName(httpContext);
                using var body = await PaymentRequestParser.ReadBodyAsync(httpContext, cancellationToken);
                var amount = PaymentRequestParser.ParseRefundAmount(body?.RootElement);
                var idempotencyKey = PaymentRequestParser.ParseIdempotencyKey(httpContext, body?.RootElement);
                var note = PaymentRequestParser.ParseRefundNote(body?.RootElement);

                var isAdmin = httpContext.User.IsInRole(BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS);
                var result = await paymentService.RefundAsync(buyerId, orderId, amount, idempotencyKey ?? string.Empty, note, isAdmin, cancellationToken);
                var refund = result.Refund;

                return Results.Ok(new
                {
                    refundId = refund.RefundId,
                    orderId = result.Order.OrderId,
                    amount = refund.Amount,
                    currency = refund.Currency,
                    status = refund.Status,
                    idempotencyKey = refund.IdempotencyKey,
                    note = refund.Note,
                    replayed = result.Replayed,
                    totalRefunded = result.TotalRefunded,
                    remainingRefundable = result.RemainingRefundable,
                    captureId = result.Order.Payment.CaptureId,
                    paymentStatus = result.Order.PaymentStatus,
                    refund,
                    refunds = result.Order.Payment.Refunds,
                    payment = result.Order.Payment,
                    order = result.Order
                });
            })
            .Produces(StatusCodes.Status200OK)
            .WithTags("OrderPaymentEndpoints");
    }
}

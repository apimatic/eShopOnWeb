using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, IPaymentService paymentService, HttpContext httpContext, CancellationToken cancellationToken) =>
            {
                var userId = PaymentEndpointHelpers.GetUserId(httpContext);
                RefundOrderRequest? request = null;
                if (httpContext.Request.ContentLength.GetValueOrDefault() > 0)
                {
                    try
                    {
                        request = await httpContext.Request.ReadFromJsonAsync<RefundOrderRequest>(cancellationToken);
                    }
                    catch (JsonException)
                    {
                        throw new PaymentOperationException("The refund request body is not valid JSON.", 400, "INVALID_REFUND_REQUEST");
                    }
                }
                request ??= new RefundOrderRequest();

                var idempotencyKey = PaymentEndpointHelpers.FirstNonEmpty(
                    request.IdempotencyKey, request.Idempotency_Key, request.Key,
                    httpContext.Request.Headers["Idempotency-Key"].ToString(),
                    httpContext.Request.Headers["X-Idempotency-Key"].ToString()) ?? string.Empty;

                var refund = await paymentService.RefundOrderAsync(
                    userId,
                    orderId,
                    request.Amount,
                    idempotencyKey,
                    request.Note ?? request.Reason,
                    cancellationToken);

                var response = new RefundResponse
                {
                    RefundId = refund.PayPalRefundId,
                    PayPalRefundId = refund.PayPalRefundId,
                    OrderId = refund.OrderId,
                    Amount = refund.Amount,
                    Currency = refund.Currency,
                    Status = refund.Status,
                    IdempotencyKey = refund.IdempotencyKey,
                    Note = refund.Note,
                    PayPalFee = refund.PayPalFee,
                    NetAmount = refund.NetAmount,
                    CreatedAt = refund.CreatedAt
                };
                return Results.Ok(response);
            })
            .Produces<RefundResponse>()
            .WithTags("PaymentEndpoints");
    }
}

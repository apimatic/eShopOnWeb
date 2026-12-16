using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.PublicApi.PaymentEndpoints;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class RefundOrderEndpoint : IEndpoint<IResult, RefundOrderRequest, IPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, RefundOrderRequest request, HttpContext httpContext, IPaymentService paymentService) =>
            {
                request.OrderId = orderId;
                request.CallerId = httpContext.User.Identity?.Name ?? string.Empty;
                request.HeaderIdempotencyKey =
                    httpContext.Request.Headers["Idempotency-Key"].FirstOrDefault() ??
                    httpContext.Request.Headers["X-Idempotency-Key"].FirstOrDefault();
                return await HandleAsync(request, paymentService);
            })
            .Produces<RefundOrderResponse>()
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(RefundOrderRequest request, IPaymentService paymentService)
    {
        if (string.IsNullOrWhiteSpace(request.CallerId))
        {
            return Results.Unauthorized();
        }

        var idempotencyKey = !string.IsNullOrWhiteSpace(request.IdempotencyKey)
            ? request.IdempotencyKey!
            : request.HeaderIdempotencyKey ?? string.Empty;

        var (order, refund) = await paymentService.RefundOrderAsync(
            request.CallerId,
            request.OrderId,
            request.Amount,
            idempotencyKey,
            request.NoteToPayer ?? request.Reason);

        var orderResponse = OrderResponseMapper.ToPaymentResponse(order);
        var refundResponse = new RefundResponse
        {
            RefundId = refund.PayPalRefundId,
            Amount = refund.Amount,
            Currency = refund.Currency,
            Status = refund.Status,
            NoteToPayer = refund.NoteToPayer,
            CreatedAt = refund.CreatedAt
        };

        var response = new RefundOrderResponse
        {
            RefundId = refund.PayPalRefundId,
            OrderId = order.Id,
            Amount = refund.Amount,
            Currency = refund.Currency,
            Status = refund.Status,
            PaymentStatus = order.PaymentStatus.ToString(),
            OrderStatus = order.Status.ToString(),
            RefundedAmount = order.RefundedAmount,
            Refund = refundResponse,
            Order = orderResponse
        };

        return Results.Ok(response);
    }
}

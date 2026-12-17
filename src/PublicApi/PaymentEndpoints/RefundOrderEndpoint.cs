using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, RefundOrderRequest? request, ClaimsPrincipal user, HttpContext httpContext, IPaymentService paymentService, CancellationToken cancellationToken) =>
            {
                var buyerId = PaymentEndpointHelpers.GetUserName(user);
                if (string.IsNullOrWhiteSpace(buyerId))
                {
                    return Results.Unauthorized();
                }

                var amount = PaymentEndpointHelpers.GetRefundAmount(request);
                var idempotencyKey = PaymentEndpointHelpers.GetRefundIdempotencyKey(request, httpContext.Request);
                var reason = request?.Reason ?? request?.NoteToPayer;

                var (order, refund, created) = await paymentService.RefundOrderAsync(
                    buyerId!,
                    orderId,
                    amount,
                    idempotencyKey ?? string.Empty,
                    reason,
                    cancellationToken);

                var response = PaymentEndpointHelpers.BuildRefundResponse(refund, order.Payment);
                response["orderId"] = order.Id;
                response["payment"] = order.Payment == null ? null : PaymentEndpointHelpers.BuildPaymentResponse(order.Payment);

                if (created)
                {
                    return Results.Created(
                        $"/api/orders/{orderId}/refunds/{response["refundId"]}",
                        response);
                }

                return Results.Ok(response);
            })
            .WithTags("OrderPaymentEndpoints");
    }
}

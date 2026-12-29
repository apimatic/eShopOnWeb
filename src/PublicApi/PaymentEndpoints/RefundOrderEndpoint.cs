using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>Refunds a fulfilled order's captured payment, fully or partly, under a caller idempotency key.</summary>
public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, RefundOrderRequest request, HttpRequest http, ClaimsPrincipal user, OrderPaymentService orders, CancellationToken ct) =>
                await PaymentEndpointSupport.RunAsync(async () =>
                {
                    var result = await orders.RefundAsync(PaymentEndpointSupport.Caller(user), orderId, request ?? new RefundOrderRequest(null, null, null),
                        http.Headers["Idempotency-Key"].ToString(), ct);
                    return Results.Ok(new { refundId = result.RefundId, status = result.Status, amount = result.Amount, remainingRefundable = result.RemainingRefundable, orderStatus = result.OrderStatus });
                }))
            .WithTags("PaymentEndpoints");
    }
}

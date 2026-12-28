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

/// <summary>Refunds a fulfilled order of the caller, in full or in part, under a caller-supplied idempotency key.</summary>
public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/refunds", [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int orderId, RefundOrderRequest request, ClaimsPrincipal user, OrderPaymentService orders, CancellationToken ct) =>
                await PaymentEndpointSupport.RunAsync(async () =>
                {
                    var result = await orders.RefundAsync(PaymentEndpointSupport.Buyer(user), orderId, request ?? new RefundOrderRequest(null, null), ct);
                    return Results.Ok(new { refundId = result.RefundId, status = result.Status, amount = result.Amount, refundedTotal = result.RefundedTotal, refundableAmount = result.RefundableAmount, order = result.Order });
                }))
            .WithTags(PaymentEndpointSupport.Tag);
    }
}

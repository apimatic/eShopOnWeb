using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>Refunds a captured payment, fully or partly, under a caller-supplied idempotency key.</summary>
public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/refunds",
            [Authorize(AuthenticationSchemes = ApiResults.Scheme)] (int orderId, RefundInput input, ClaimsPrincipal user, PaymentService svc) =>
                ApiResults.Run(async () =>
                {
                    var refund = await svc.RefundAsync(ApiResults.Caller(user), orderId, input);
                    return Results.Ok(new { refundId = refund.RefundId, refund });
                }))
            .WithTags("PaymentEndpoints");
    }
}

using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public record RefundOrderRequest(string BuyerId, int OrderId, RefundInput Body);

/// <summary>Refunds a fulfilled order in full or in part; repeating a request under the same idempotencyKey never refunds twice.</summary>
public class RefundOrderEndpoint : IEndpoint<IResult, RefundOrderRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, RefundInput body, ClaimsPrincipal user, PaymentService svc) =>
                await PaymentResults.Run(() => HandleAsync(new RefundOrderRequest(PaymentResults.Buyer(user), orderId, body), svc)))
            .Produces<object>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(RefundOrderRequest request, PaymentService svc)
    {
        var (refund, order, replayed) = await svc.RefundAsync(request.BuyerId, request.OrderId, request.Body);
        return Results.Ok(new
        {
            refundId = refund.RefundId,
            status = refund.Status,
            amount = refund.Amount,
            currency = refund.Currency,
            idempotencyKey = refund.IdempotencyKey,
            replayed,
            order
        });
    }
}

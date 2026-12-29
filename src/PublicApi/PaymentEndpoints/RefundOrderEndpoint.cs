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

public class RefundOrderRequest : BaseRequest
{
    public int OrderId { get; init; }
    public string BuyerId { get; init; } = string.Empty;
    public RefundRequestBody Body { get; init; } = new();
}

public record RefundOrderResponse(string RefundId, string Status, decimal Amount, string IdempotencyKey, OrderView Order);

/// <summary>
/// Refunds the captured payment of the shopper's own order, in full or in part, under a caller-supplied idempotency key
/// </summary>
public class RefundOrderEndpoint : IEndpoint<IResult, RefundOrderRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, RefundRequestBody body, ClaimsPrincipal user, PaymentService service) =>
            {
                return await HandleAsync(new RefundOrderRequest { OrderId = orderId, BuyerId = user.Identity!.Name!, Body = body }, service);
            })
            .Produces<RefundOrderResponse>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(RefundOrderRequest request, PaymentService service)
    {
        var (order, refund) = await service.Refund(request.OrderId, request.BuyerId, request.Body, default);
        return Results.Ok(new RefundOrderResponse(refund.RefundId, refund.Status, refund.Amount, refund.IdempotencyKey, order));
    }
}

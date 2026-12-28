using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class RefundOrderRequest : BaseRequest
{
    public int OrderId { get; init; }
    public string Shopper { get; init; } = string.Empty;
    public RefundInput Body { get; init; } = default!;
}

/// <summary>Refunds a captured payment, in full or in part. Idempotent per caller-supplied key.</summary>
public class RefundOrderEndpoint : IEndpoint<IResult, RefundOrderRequest, IOrderPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, RefundInput body, ClaimsPrincipal user, IOrderPaymentService service) =>
            {
                return await HandleAsync(new RefundOrderRequest { OrderId = orderId, Shopper = PaymentResults.Shopper(user), Body = body }, service);
            })
            .Produces<OrderView>()
            .WithTags("PaymentEndpoints");
    }

    public Task<IResult> HandleAsync(RefundOrderRequest request, IOrderPaymentService service) =>
        PaymentResults.RunAsync(async () =>
        {
            var (order, refund) = await service.RefundAsync(request.OrderId, request.Shopper, request.Body);
            return Results.Ok(new { refundId = refund.RefundId, refund, order });
        });
}

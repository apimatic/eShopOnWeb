using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class RefundOrderEndpoint : IEndpoint<IResult, RefundOrderRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, RefundOrderRequest request, HttpContext httpContext, PaymentService paymentService) =>
            {
                request.BuyerId = PaymentInputParser.GetBuyerId(httpContext.User);
                request.IsAdmin = PaymentInputParser.IsAdministrator(httpContext.User);
                if (string.IsNullOrWhiteSpace(request.IdempotencyKey))
                {
                    request.IdempotencyKey = httpContext.Request.Headers["Idempotency-Key"].FirstOrDefault()
                        ?? httpContext.Request.Headers["X-Idempotency-Key"].FirstOrDefault();
                }

                return await HandleAsync(orderId, request, paymentService);
            })
            .Produces<RefundOrderResponse>()
            .WithTags("OrderEndpoints");
    }

    public Task<IResult> HandleAsync(RefundOrderRequest request, PaymentService paymentService)
    {
        throw new System.InvalidOperationException("Use the order-scoped overload.");
    }

    public async Task<IResult> HandleAsync(int orderId, RefundOrderRequest request, PaymentService paymentService)
    {
        var refund = await paymentService.RefundOrderAsync(request.BuyerId, request.IsAdmin, orderId, request, default);
        return Results.Ok(refund);
    }
}

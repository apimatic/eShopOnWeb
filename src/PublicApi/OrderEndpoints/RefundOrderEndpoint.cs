using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, HttpContext context, IPaymentService paymentService) =>
            {
                var shopperId = PaymentApiHelpers.GetCallerIdentity(context.User);
                var body = await PaymentApiHelpers.ReadJsonBodyAsync(context.Request, context.RequestAborted);
                var (amount, idempotencyKey) = PaymentApiHelpers.ParseRefundRequest(body, context.Request);
                var result = await paymentService.RefundOrderAsync(shopperId, orderId, amount, idempotencyKey, context.RequestAborted);
                return Results.Ok(PaymentApiHelpers.ToRefundResultResponse(result));
            })
            .WithTags("OrderEndpoints");
    }
}

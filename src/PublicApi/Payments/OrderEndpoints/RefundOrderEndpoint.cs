using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Payments.OrderEndpoints;

public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext http, int orderId, RefundOrderRequest request, IPaymentService paymentService, CancellationToken cancellationToken) =>
            {
                var buyerId = PaymentEndpointHelpers.RequireBuyer(http.User);
                var headerKey = http.Request.Headers["Idempotency-Key"].FirstOrDefault();
                var response = await paymentService.RefundOrderAsync(buyerId, orderId, request, headerKey, cancellationToken);
                return Results.Ok(response);
            })
            .Produces<RefundOrderResponse>()
            .WithTags("OrderEndpoints");
    }
}

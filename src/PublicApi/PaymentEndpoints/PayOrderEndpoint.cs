using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>
/// Authorizes the order total with PayPal using a one-off card or a saved card.
/// </summary>
public class PayOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PayOrderRequest request, HttpContext httpContext, IPaymentService paymentService, CancellationToken cancellationToken) =>
            {
                var buyerId = httpContext.User.Identity?.Name ?? string.Empty;
                var order = await paymentService.PayOrderAsync(
                    buyerId,
                    orderId,
                    new PayOrderCommand
                    {
                        Card = request.ResolveCard(),
                        PaymentMethodId = request.ResolvePaymentMethodId()
                    },
                    cancellationToken);
                return Results.Ok(order);
            })
            .Produces<OrderDto>()
            .WithTags("PaymentEndpoints");
    }
}

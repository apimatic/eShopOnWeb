using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class PayOrderEndpoint : IEndpoint
{
    private readonly IPaymentService _paymentService;

    public PayOrderEndpoint(IPaymentService paymentService)
    {
        _paymentService = paymentService;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PayOrderRequest request, ClaimsPrincipal user, CancellationToken cancellationToken) =>
            {
                var buyerId = PaymentRequestMapping.GetUserName(user);
                if (string.IsNullOrWhiteSpace(buyerId))
                {
                    return Results.Unauthorized();
                }

                var paymentMethodId = request.PaymentMethodId ?? request.SavedPaymentMethodId;
                var card = PaymentRequestMapping.ToCardDetails(request);
                var order = await _paymentService.PayOrderAsync(buyerId,
                    orderId,
                    new PayOrderCommand(paymentMethodId, card),
                    cancellationToken);
                return Results.Ok(OrderResponse.FromOrder(order));
            })
            .Accepts<PayOrderRequest>("application/json")
            .Produces<OrderResponse>()
            .WithTags("OrderEndpoints");
    }
}

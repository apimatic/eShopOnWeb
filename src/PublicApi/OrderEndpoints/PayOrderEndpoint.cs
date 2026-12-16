using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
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
            (int orderId, PayOrderRequest request, HttpContext context) =>
            {
                var buyerId = context.User.GetShopperId();
                var cardRequest = request.ResolveCard();
                var card = cardRequest?.ToDomain();
                if (cardRequest is null && !request.ResolvePaymentMethodId().HasValue)
                {
                    throw new ValidationException("Card details or paymentMethodId are required.");
                }

                var result = await _paymentService.PayOrderAsync(
                    buyerId,
                    orderId,
                    request.ResolvePaymentMethodId(),
                    card,
                    context.RequestAborted);
                return Results.Ok(OrderResponse.From(result, request.CorrelationId()));
            })
            .Produces<OrderResponse>()
            .WithTags("OrderEndpoints");
    }
}

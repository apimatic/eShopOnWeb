using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

/// <summary>
/// Authorizes (holds, does not take) the order total on PayPal with a one-off card or one of the caller's
/// saved cards. Repeating it never authorizes twice.
/// </summary>
public class PayOrderEndpoint : IEndpoint<IResult, PayOrderRequest, OrderPaymentService>
{
    private readonly IPaymentGateway _gateway;

    public PayOrderEndpoint(IPaymentGateway gateway)
    {
        _gateway = gateway;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PayOrderBody body, ClaimsPrincipal user, OrderPaymentService orders, HttpContext context) =>
            {
                return await HandleAsync(new PayOrderRequest(user.GetBuyerId(), orderId, body, context.RequestAborted), orders);
            })
            .Produces<OrderResponse>()
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(PayOrderRequest request, OrderPaymentService orders)
    {
        CardDetails? card = null;
        if (request.Body.Card is not null)
        {
            card = request.Body.Card.ToCardDetails();
            SavedCardService.ValidateCard(card, DateTimeOffset.UtcNow);
        }

        var order = await orders.PayAsync(request.BuyerId, request.OrderId,
            new PaymentSourceRequest(card, request.Body.PaymentMethodId), request.CancellationToken);
        return Results.Ok(new OrderResponse(request.CorrelationId(), OrderDto.From(order, _gateway.Currency)));
    }
}

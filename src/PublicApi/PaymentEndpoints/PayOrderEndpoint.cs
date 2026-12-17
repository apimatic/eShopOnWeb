using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class PayOrderEndpoint : IEndpoint<IResult, PayOrderRequest, IPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PayOrderRequest request, ClaimsPrincipal user, IPaymentService paymentService) =>
            {
                request.OrderId = orderId;
                request.BuyerId = CallerIdentity.GetBuyerId(user);
                return await HandleAsync(request, paymentService);
            })
            .Produces<OrderResponse>()
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(PayOrderRequest request, IPaymentService paymentService)
    {
        var paymentMethodId = request.ResolvePaymentMethodId();
        var card = request.ResolveCard();
        var hasCardDetails = !string.IsNullOrWhiteSpace(card.Number) || !string.IsNullOrWhiteSpace(card.Expiry);

        if (paymentMethodId.HasValue && hasCardDetails)
        {
            throw new PaymentException(
                400,
                "MULTIPLE_PAYMENT_SOURCES",
                "Specify either a saved payment method or card details, not both.");
        }

        var model = new PayOrderModel
        {
            PaymentMethodId = paymentMethodId,
            Card = paymentMethodId.HasValue ? null : card
        };

        var order = await paymentService.PayOrderAsync(request.BuyerId, request.OrderId, model);
        return Results.Ok(PaymentResponseMapper.ToResponse(order));
    }
}

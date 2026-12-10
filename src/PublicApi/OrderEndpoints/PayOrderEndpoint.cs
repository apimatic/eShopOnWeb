using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

/// <summary>
/// Authorizes (holds, does not take) the order total on a card — one-off card details or a saved card.
/// </summary>
public class PayOrderEndpoint : IEndpoint
{
    private readonly IPaymentGateway _gateway;

    public PayOrderEndpoint(IPaymentGateway gateway)
    {
        _gateway = gateway;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PayOrderRequest request, ClaimsPrincipal user, OrderPaymentService service, CancellationToken ct) =>
            {
                return await HandleAsync(orderId, request, CallerIdentity.BuyerId(user), service, ct);
            })
            .Produces<OrderResponse>()
            .Produces<OrderResponse>(StatusCodes.Status202Accepted)
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(int orderId, PayOrderRequest request, string buyerId, OrderPaymentService service, CancellationToken ct)
    {
        var card = request.Card?.ToCardDetails();
        var result = await service.PayAsync(buyerId, orderId, card, request.PaymentMethodId, ct);

        var response = new OrderResponse(request.CorrelationId())
        {
            OrderId = result.Order.Id,
            Order = OrderMapping.ToDto(result.Order, result.Payment, _gateway.Currency),
        };

        // 202: PayPal has the request but the hold is not confirmed (pending) or its outcome is still being settled.
        return result.Payment?.Status is PaymentStatus.AuthorizationPending or PaymentStatus.OutcomeUnknown
            ? Results.Accepted("api/my-orders", response)
            : Results.Ok(response);
    }
}

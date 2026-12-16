using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderPaymentEndpoints;

public class PayOrderEndpoint : IEndpoint<IResult, int, PayOrderRequest, HttpContext>
{
    private readonly IPaymentService _paymentService;

    public PayOrderEndpoint(IPaymentService paymentService)
    {
        _paymentService = paymentService;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int orderId, PayOrderRequest request, HttpContext httpContext) =>
                await HandleAsync(orderId, request, httpContext))
            .Produces<PayOrderResponse>()
            .WithTags("OrderPaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(int orderId, PayOrderRequest request, HttpContext httpContext)
    {
        var ownerId = EndpointIdentity.GetCallerId(httpContext);
        var paymentMethodId = OrderPaymentRequestMapper.ToIntOrNull(request.PaymentMethodId) ??
                              OrderPaymentRequestMapper.ToIntOrNull(request.SavedPaymentMethodId);
        var card = OrderPaymentRequestMapper.ToCard(request);

        var payment = await _paymentService.PayOrderAsync(ownerId, orderId, card, paymentMethodId,
            httpContext.RequestAborted);

        var response = new PayOrderResponse
        {
            OrderId = payment.OrderId,
            Total = payment.Amount,
            Currency = payment.Currency,
            PaymentStatus = payment.Status.ToString(),
            FulfilmentStatus = FulfilmentState.NotFulfilled.ToString(),
            PayPalOrderId = payment.PayPalOrderId,
            AuthorizationId = payment.AuthorizationId,
            AuthorizationStatus = payment.AuthorizationStatus,
            AuthorizationExpiresAt = payment.AuthorizationExpiresAt,
            Payment = OrderPaymentMapper.ToPayment(payment)
        };
        return Results.Ok(response);
    }
}

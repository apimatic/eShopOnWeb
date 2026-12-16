using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class PayOrderEndpoint : IEndpoint<IResult, PayOrderRequest, OrderPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PayOrderRequest request, ClaimsPrincipal user, OrderPaymentService service) =>
            {
                request.OrderId = orderId;
                request.BuyerId = user.GetCallerId();
                return await HandleAsync(request, service);
            })
            .Produces<PayOrderResponse>()
            .WithTags("OrderPayments");
    }

    public async Task<IResult> HandleAsync(PayOrderRequest request, OrderPaymentService service)
    {
        var paymentMethodId = request.ResolvePaymentMethodId();
        var cardInput = paymentMethodId.HasValue ? null : request.ResolveCardSource().ToInput();
        var result = await service.PayOrderAsync(request.OrderId, request.BuyerId!, cardInput, paymentMethodId);
        var order = result.Order;
        var payment = order.Payment;
        var paymentDto = PaymentDtoMapper.ToDto(payment);
        var authorizedAmount = payment?.AuthorizedAmount ?? Math.Round(order.Total(), 2, MidpointRounding.AwayFromZero);

        var response = new PayOrderResponse
        {
            OrderId = order.Id,
            Status = order.Status.ToString(),
            PaymentStatus = payment?.Status.ToString() ?? string.Empty,
            PayPalOrderId = payment?.PayPalOrderId,
            AuthorizationId = payment?.AuthorizationId,
            AuthorizationStatus = payment?.AuthorizationStatus,
            AuthorizationExpiresAt = payment?.AuthorizationExpiresAt,
            AuthorizedAmount = authorizedAmount,
            Amount = authorizedAmount,
            Currency = payment?.Currency ?? string.Empty,
            AlreadyAuthorized = result.AlreadyAuthorized,
            Payment = paymentDto
        };
        return Results.Ok(response);
    }
}

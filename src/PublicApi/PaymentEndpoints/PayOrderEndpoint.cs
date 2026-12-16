using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class PayOrderEndpoint : IEndpoint<IResult, PayOrderRequest, IPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, HttpContext httpContext, [FromBody] PayOrderRequest request, IPaymentService paymentService) =>
            {
                request.OrderId = orderId;
                request.BuyerId = httpContext.User.Identity?.Name ?? string.Empty;
                return await HandleAsync(request, paymentService);
            })
            .Produces<PayOrderResponse>()
            .Produces(400)
            .Produces(401)
            .Produces(404)
            .Produces(409)
            .Produces(422)
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(PayOrderRequest request, IPaymentService paymentService)
    {
        if (string.IsNullOrWhiteSpace(request.BuyerId))
        {
            return Results.Unauthorized();
        }

        var command = new PayOrderCommand
        {
            OrderId = request.OrderId,
            BuyerId = request.BuyerId,
            PaymentMethodId = request.PaymentMethodId ?? request.SavedPaymentMethodId,
            Card = request.ResolveCard()
        };

        var result = await paymentService.PayOrderAsync(command);
        if (!result.Success || result.Value is null)
        {
            return PaymentEndpointResults.Error(result);
        }

        var summary = result.Value;
        var payment = summary.Payment;
        var response = new PayOrderResponse(request.CorrelationId())
        {
            OrderId = summary.OrderId,
            PaymentStatus = summary.PaymentStatus,
            FulfilmentStatus = summary.FulfilmentStatus,
            PayPalOrderId = payment?.PayPalOrderId,
            PayPalAuthorizationId = payment?.PayPalAuthorizationId,
            AuthorizationId = payment?.PayPalAuthorizationId,
            AuthorizationStatus = payment?.AuthorizationStatus,
            AuthorizationExpiresAt = payment?.AuthorizationExpiresAt,
            Amount = payment?.Amount ?? summary.Total,
            Currency = summary.Currency,
            Captured = payment?.CapturedAmount.HasValue ?? false,
            Order = summary,
            Payment = payment
        };

        return Results.Ok(response);
    }
}

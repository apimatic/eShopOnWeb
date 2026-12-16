using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class RefundOrderEndpoint : IEndpoint<IResult, HttpContext, IPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext httpContext, IPaymentService paymentService) =>
            {
                return await HandleAsync(httpContext, paymentService);
            })
            .Produces(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status201Created)
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(HttpContext httpContext, IPaymentService paymentService)
    {
        var orderId = ParseRouteId(httpContext, "orderId");
        var body = await PaymentRequestReader.ReadBodyAsync(httpContext, httpContext.RequestAborted);
        var callerId = PaymentRequestReader.GetUserName(httpContext);
        var idempotencyKey = PaymentRequestReader.ParseRefundIdempotencyKey(httpContext, body);
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw new Microsoft.eShopWeb.ApplicationCore.Exceptions.PaymentOperationException(
                400,
                "An idempotency key is required for refunds (supply idempotencyKey in the body or an Idempotency-Key header).");
        }

        var result = await paymentService.RefundOrderAsync(
            orderId,
            callerId,
            PaymentRequestReader.IsAdministrator(httpContext),
            PaymentRequestReader.ParseRefundAmount(body),
            idempotencyKey,
            PaymentRequestReader.ParseRefundReason(body),
            httpContext.RequestAborted);

        var response = PaymentResponseBuilder.Refund(result);
        return result.IdempotentReplay
            ? Results.Ok(response)
            : Results.Created($"/api/orders/{orderId}/refunds/{result.RefundId}", response);
    }

    private static int ParseRouteId(HttpContext httpContext, string name)
    {
        var value = httpContext.Request.RouteValues[name]?.ToString();
        if (!int.TryParse(value, out var id))
        {
            throw new Microsoft.eShopWeb.ApplicationCore.Exceptions.PaymentOperationException(400, $"Route parameter '{name}' must be an integer.");
        }
        return id;
    }
}

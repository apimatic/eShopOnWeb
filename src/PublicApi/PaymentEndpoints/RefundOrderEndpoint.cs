using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class RefundOrderEndpoint : IEndpoint<IResult, RefundOrderRequest, OrderPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, ClaimsPrincipal user, HttpContext httpContext, OrderPaymentService service) =>
            {
                RefundOrderRequest request;
                var hasBody = httpContext.Request.ContentLength is > 0 ||
                              (httpContext.Request.ContentLength is null && !string.IsNullOrWhiteSpace(httpContext.Request.ContentType));
                if (hasBody)
                {
                    try
                    {
                        request = await httpContext.Request.ReadFromJsonAsync<RefundOrderRequest>() ?? new RefundOrderRequest();
                    }
                    catch (JsonException)
                    {
                        throw new PaymentValidationException("Refund request body is not valid JSON.");
                    }
                }
                else
                {
                    request = new RefundOrderRequest();
                }

                request.OrderId = orderId;
                request.BuyerId = user.GetCallerId();
                request.IsAdministrator = user.IsAdministrator();
                if (string.IsNullOrWhiteSpace(request.ResolveIdempotencyKey()))
                {
                    request.IdempotencyKey = httpContext.Request.Headers["Idempotency-Key"].FirstOrDefault()
                        ?? httpContext.Request.Headers["X-Idempotency-Key"].FirstOrDefault();
                }
                return await HandleAsync(request, service);
            })
            .Produces<RefundOrderResponse>(201)
            .WithTags("OrderPayments");
    }

    public async Task<IResult> HandleAsync(RefundOrderRequest request, OrderPaymentService service)
    {
        var result = await service.RefundOrderAsync(
            request.OrderId,
            request.BuyerId!,
            request.IsAdministrator,
            request.Amount,
            request.ResolveIdempotencyKey(),
            request.ResolveNote());

        var order = result.Order;
        var refund = result.Refund;
        var response = new RefundOrderResponse
        {
            RefundId = refund.PayPalRefundId,
            OrderId = order.Id,
            CaptureId = order.Payment?.CaptureId,
            Amount = refund.Amount,
            Currency = refund.Currency,
            Status = refund.Status,
            IdempotencyKey = refund.IdempotencyKey,
            TotalRefunded = result.TotalRefunded,
            RemainingRefundable = result.RemainingRefundable,
            AlreadyExisted = result.AlreadyExisted,
            CreatedAt = refund.CreatedAt,
            Payment = PaymentDtoMapper.ToDto(order.Payment)
        };

        if (result.AlreadyExisted)
        {
            return Results.Ok(response);
        }
        return Results.Created($"api/orders/{order.Id}/refunds/{refund.Id}", response);
    }
}

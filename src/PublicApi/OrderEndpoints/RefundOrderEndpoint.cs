using System.Linq;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class RefundOrderEndpoint : IEndpoint
{
    private readonly IPaymentService _paymentService;

    public RefundOrderEndpoint(IPaymentService paymentService)
    {
        _paymentService = paymentService;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, RefundOrderRequest? request, HttpContext context) =>
            {
                request ??= new RefundOrderRequest();
                var idempotencyKey = !string.IsNullOrWhiteSpace(request.IdempotencyKey)
                    ? request.IdempotencyKey
                    : context.Request.Headers["Idempotency-Key"].FirstOrDefault()
                        ?? context.Request.Headers["PayPal-Request-Id"].FirstOrDefault();
                if (string.IsNullOrWhiteSpace(idempotencyKey))
                {
                    throw new ValidationException("idempotencyKey is required (body field idempotencyKey or Idempotency-Key header).");
                }

                var result = await _paymentService.RefundOrderAsync(
                    orderId,
                    request.ResolveAmount(),
                    idempotencyKey,
                    request.Note ?? request.Reason,
                    context.RequestAborted);
                return Results.Ok(new RefundOrderResponse(request.CorrelationId())
                {
                    OrderId = result.OrderId,
                    RefundId = result.RefundId,
                    Amount = result.Amount,
                    Currency = result.Currency,
                    Status = result.Status,
                    TotalRefundedAmount = result.TotalRefundedAmount
                });
            })
            .Produces<RefundOrderResponse>()
            .WithTags("OrderEndpoints");
    }
}

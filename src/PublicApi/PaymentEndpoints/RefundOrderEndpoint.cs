using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class RefundOrderEndpoint : IEndpoint<IResult, RefundOrderRequest, IPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, HttpContext httpContext, [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] RefundOrderRequest? request, IPaymentService paymentService) =>
            {
                request ??= new RefundOrderRequest();
                request.OrderId = orderId;
                request.CallerId = httpContext.User.Identity?.Name ?? string.Empty;
                request.IsAdministrator = httpContext.User.IsInRole(BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS);
                if (string.IsNullOrWhiteSpace(request.IdempotencyKey) && string.IsNullOrWhiteSpace(request.IdempotencyKeySnake))
                {
                    var headerKey = httpContext.Request.Headers["Idempotency-Key"].ToString();
                    if (string.IsNullOrWhiteSpace(headerKey))
                    {
                        headerKey = httpContext.Request.Headers["X-Idempotency-Key"].ToString();
                    }
                    if (string.IsNullOrWhiteSpace(headerKey))
                    {
                        headerKey = httpContext.Request.Headers["PayPal-Request-Id"].ToString();
                    }
                    request.IdempotencyKey = headerKey;
                }
                return await HandleAsync(request, paymentService);
            })
            .Produces<RefundOrderResponse>(201)
            .Produces(200)
            .Produces(400)
            .Produces(401)
            .Produces(404)
            .Produces(409)
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(RefundOrderRequest request, IPaymentService paymentService)
    {
        if (string.IsNullOrWhiteSpace(request.CallerId))
        {
            return Results.Unauthorized();
        }

        var command = new RefundOrderCommand
        {
            OrderId = request.OrderId,
            CallerId = request.CallerId,
            IsAdministrator = request.IsAdministrator,
            Amount = request.Amount ?? request.RefundAmount,
            IdempotencyKey = string.IsNullOrWhiteSpace(request.IdempotencyKey) ? request.IdempotencyKeySnake ?? string.Empty : request.IdempotencyKey!,
            Reason = request.Reason ?? request.NoteToPayer
        };

        var result = await paymentService.RefundOrderAsync(command);
        if (!result.Success || result.Value is null)
        {
            return PaymentEndpointResults.Error(result);
        }

        var refund = result.Value;
        var response = new RefundOrderResponse(request.CorrelationId())
        {
            RefundId = refund.RefundId,
            OrderId = refund.OrderId,
            PayPalRefundId = refund.PayPalRefundId,
            Amount = refund.Amount,
            Currency = refund.Currency,
            Status = refund.Status,
            IdempotencyKey = refund.IdempotencyKey,
            RefundedAmount = refund.RefundedAmount,
            RemainingRefundableAmount = refund.RemainingRefundableAmount,
            PaymentStatus = refund.PaymentStatus,
            Refund = refund
        };

        return Results.Json(response, statusCode: result.StatusCode);
    }
}


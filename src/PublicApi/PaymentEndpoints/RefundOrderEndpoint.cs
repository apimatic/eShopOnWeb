using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, RefundOrderRequest request, HttpContext httpContext, IOrderPaymentService paymentService, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(orderId, request, httpContext, paymentService, cancellationToken);
            })
            .Produces<RefundOrderResponse>()
            .WithTags("OrderPaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(
        int orderId,
        RefundOrderRequest request,
        HttpContext httpContext,
        IOrderPaymentService paymentService,
        CancellationToken cancellationToken)
    {
        var username = PaymentEndpointHelpers.GetUsername(httpContext);
        var idempotencyKey = request.IdempotencyKey ?? request.Key;
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            idempotencyKey = httpContext.Request.Headers["Idempotency-Key"].FirstOrDefault();
        }

        var refund = await paymentService.RefundOrderAsync(
            orderId,
            username,
            idempotencyKey ?? string.Empty,
            request.Amount ?? request.RefundAmount,
            cancellationToken);

        var order = await paymentService.GetOrderAsync(orderId, username, cancellationToken);
        var response = new RefundOrderResponse
        {
            RefundId = refund.PayPalRefundId ?? string.Empty,
            OrderId = orderId,
            Amount = refund.Amount,
            Status = refund.Status,
            IdempotencyKey = refund.IdempotencyKey,
            RefundedAmount = order.RefundedAmount,
            CompletedAt = refund.CompletedAt
        };
        return Results.Ok(response);
    }
}

public class RefundOrderRequest : BaseRequest
{
    public string? IdempotencyKey { get; set; }
    public string? Key { get; set; }
    public decimal? Amount { get; set; }
    public decimal? RefundAmount { get; set; }
    public string? Reason { get; set; }
}

public class RefundOrderResponse : BaseResponse
{
    public string RefundId { get; set; } = string.Empty;
    public int OrderId { get; set; }
    public decimal Amount { get; set; }
    public string Status { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;
    public decimal RefundedAmount { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
}

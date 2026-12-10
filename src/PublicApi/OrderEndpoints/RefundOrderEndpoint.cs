using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

/// <summary>
/// Refunds the caller's fulfilled order in full or in part. Requires an idempotency key (body
/// <c>idempotencyKey</c> or the <c>Idempotency-Key</c> header): the same key never refunds twice.
/// </summary>
public class RefundOrderEndpoint : IEndpoint<IResult, RefundOrderRequest, OrderPaymentService>
{
    private readonly IPaymentGateway _gateway;

    public RefundOrderEndpoint(IPaymentGateway gateway)
    {
        _gateway = gateway;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, RefundOrderBody? body, [FromHeader(Name = "Idempotency-Key")] string? idempotencyKeyHeader,
             ClaimsPrincipal user, OrderPaymentService orders, HttpContext context) =>
            {
                var bodyKey = body?.IdempotencyKey;
                if (!string.IsNullOrWhiteSpace(bodyKey) && !string.IsNullOrWhiteSpace(idempotencyKeyHeader)
                    && !string.Equals(bodyKey.Trim(), idempotencyKeyHeader.Trim(), StringComparison.Ordinal))
                {
                    throw PaymentException.Invalid("The idempotencyKey in the body and the Idempotency-Key header differ.");
                }

                var key = (string.IsNullOrWhiteSpace(bodyKey) ? idempotencyKeyHeader : bodyKey)?.Trim() ?? string.Empty;
                return await HandleAsync(new RefundOrderRequest(user.GetBuyerId(), orderId, body?.Amount, key, context.RequestAborted), orders);
            })
            .Produces<RefundOrderResponse>(StatusCodes.Status201Created)
            .Produces<RefundOrderResponse>()
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(RefundOrderRequest request, OrderPaymentService orders)
    {
        var outcome = await orders.RefundAsync(request.BuyerId, request.OrderId, request.Amount, request.IdempotencyKey, request.CancellationToken);
        var response = new RefundOrderResponse(request.CorrelationId())
        {
            RefundId = outcome.Refund.ProviderRefundId,
            OrderId = outcome.Order.Id,
            Amount = outcome.Refund.Amount,
            Currency = outcome.Refund.Currency,
            Status = outcome.Refund.Status,
            IdempotencyKey = outcome.Refund.IdempotencyKey,
            Replayed = outcome.Replayed,
            Order = OrderDto.From(outcome.Order, _gateway.Currency),
        };

        // A repeat under the same key returns the original refund instead of making a new one.
        return outcome.Replayed
            ? Results.Ok(response)
            : Results.Created($"api/orders/{request.OrderId}/refunds/{response.RefundId}", response);
    }
}

public class RefundOrderResponse : BaseResponse
{
    public RefundOrderResponse(Guid correlationId) : base(correlationId)
    {
    }

    public RefundOrderResponse()
    {
    }

    public string RefundId { get; set; } = string.Empty;
    public int OrderId { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;

    /// <summary>True when this key had already been used: the original refund is returned and nothing new was refunded.</summary>
    public bool Replayed { get; set; }
    public OrderDto Order { get; set; } = new();
}

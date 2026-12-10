using System;
using System.Security.Claims;
using System.Threading;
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

public class RefundOrderRequest : BaseRequest
{
    /// <summary>Amount to refund; omit for everything still refundable.</summary>
    public decimal? Amount { get; set; }

    /// <summary>Caller-supplied idempotency key (may also be sent as the Idempotency-Key header).</summary>
    public string? IdempotencyKey { get; set; }

    internal int OrderId { get; set; }
    internal string BuyerId { get; set; } = string.Empty;
    internal CancellationToken CancellationToken { get; set; }
}

public class RefundResponse : BaseResponse
{
    public RefundResponse(Guid correlationId) : base(correlationId) { }

    public RefundResponse() { }

    public int? RefundId { get; set; }
    public int OrderId { get; set; }
    public string? Outcome { get; set; }
    public string? Message { get; set; }
    public RefundDto? Refund { get; set; }
    public OrderResponse? Order { get; set; }
}

/// <summary>
/// Refunds the captured payment of the caller's order, in full or in part. Repeating a request under the same
/// idempotency key never refunds twice; distinct keys are distinct refunds, never beyond what was captured.
/// </summary>
public class RefundOrderEndpoint : IEndpoint<IResult, RefundOrderRequest, OrderPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, RefundOrderRequest? request, [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
                ClaimsPrincipal user, OrderPaymentService service, CancellationToken ct) =>
            {
                request ??= new RefundOrderRequest();
                if (!string.IsNullOrWhiteSpace(idempotencyKey) && !string.IsNullOrWhiteSpace(request.IdempotencyKey)
                    && !string.Equals(idempotencyKey, request.IdempotencyKey, StringComparison.Ordinal))
                {
                    throw new PaymentValidationException("The Idempotency-Key header and the body's idempotencyKey differ.");
                }
                request.IdempotencyKey = string.IsNullOrWhiteSpace(idempotencyKey) ? request.IdempotencyKey : idempotencyKey;
                request.OrderId = orderId;
                request.BuyerId = PaymentResults.BuyerId(user);
                request.CancellationToken = ct;
                return await HandleAsync(request, service);
            })
            .Produces<RefundResponse>(StatusCodes.Status201Created)
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(RefundOrderRequest request, OrderPaymentService service)
    {
        var result = await service.RefundAsync(request.BuyerId, request.OrderId, request.Amount, request.IdempotencyKey, request.CancellationToken);
        var body = new RefundResponse(request.CorrelationId())
        {
            RefundId = result.Refund?.Id,
            OrderId = result.Order.Id,
            Outcome = result.Outcome.ToString(),
            Message = result.Message,
            Refund = result.Refund is null ? null : RefundDto.From(result.Refund),
            Order = OrderResponse.From(result.Order, service.Currency, request.CorrelationId()),
        };
        if (result.Outcome == PaymentActionOutcome.Declined)
            return Results.Json(body, statusCode: StatusCodes.Status422UnprocessableEntity);
        return PaymentResults.ForOutcome(result.Outcome, body, StatusCodes.Status201Created);
    }
}

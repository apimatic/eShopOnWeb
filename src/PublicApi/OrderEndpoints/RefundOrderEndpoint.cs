using System.Security.Claims;
using System.Text.Json.Serialization;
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
    /// <summary>Amount to refund; omit to refund everything still refundable.</summary>
    public decimal? Amount { get; set; }

    /// <summary>Caller-chosen idempotency key (or send it as the <c>Idempotency-Key</c> header).</summary>
    public string? IdempotencyKey { get; set; }

    /// <summary>Optional note PayPal shows the shopper.</summary>
    public string? Note { get; set; }

    [JsonIgnore] internal int OrderId { get; set; }
    [JsonIgnore] internal string BuyerId { get; set; } = "";
    [JsonIgnore] internal CancellationToken CancellationToken { get; set; }
}

public class RefundOrderResponse : BaseResponse
{
    public RefundOrderResponse(System.Guid correlationId) : base(correlationId) { }
    public string RefundId { get; set; } = "";
    public int OrderId { get; set; }
    public RefundDto Refund { get; set; } = new();
    public OrderDto Order { get; set; } = new();
}

/// <summary>
/// Refunds a fulfilled order's captured payment in full or in part. A repeat under the same idempotency key returns
/// the original refund (200) instead of refunding again; distinct keys are distinct refunds.
/// </summary>
public class RefundOrderEndpoint : IEndpoint<IResult, RefundOrderRequest, OrderPaymentService>
{
    public const string IdempotencyKeyHeader = "Idempotency-Key";

    private readonly IPaymentGateway _gateway;

    public RefundOrderEndpoint(IPaymentGateway gateway)
    {
        _gateway = gateway;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, RefundOrderRequest? request, [FromHeader(Name = IdempotencyKeyHeader)] string? idempotencyKey,
                ClaimsPrincipal user, OrderPaymentService service, CancellationToken cancellationToken) =>
            {
                request ??= new RefundOrderRequest(); // a full refund may be sent with no body at all
                if (!string.IsNullOrWhiteSpace(idempotencyKey))
                {
                    if (!string.IsNullOrWhiteSpace(request.IdempotencyKey) && request.IdempotencyKey != idempotencyKey)
                        throw new PaymentException(PaymentErrorCode.Validation, "The Idempotency-Key header and the idempotencyKey field differ.");
                    request.IdempotencyKey = idempotencyKey;
                }
                request.OrderId = orderId;
                request.BuyerId = user.BuyerId();
                request.CancellationToken = cancellationToken;
                return await HandleAsync(request, service);
            })
            .Produces<RefundOrderResponse>(StatusCodes.Status201Created)
            .Produces<RefundOrderResponse>()
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(RefundOrderRequest request, OrderPaymentService service)
    {
        var outcome = await service.RefundAsync(request.BuyerId, request.OrderId, request.Amount,
            request.IdempotencyKey ?? "", request.Note, request.CancellationToken);

        var response = new RefundOrderResponse(request.CorrelationId())
        {
            RefundId = outcome.Refund.ProviderRefundId,
            OrderId = outcome.Order.Id,
            Refund = outcome.Refund.ToDto(),
            Order = outcome.Order.ToDto(_gateway.Currency),
        };
        return outcome.Created
            ? Results.Created($"api/orders/{outcome.Order.Id}/refunds/{response.RefundId}", response)
            : Results.Ok(response);
    }
}

using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

/// <summary>
/// Returns captured money for the caller's fulfilled order, in full or in part, idempotently per caller-supplied key.
/// </summary>
public class RefundOrderEndpoint : IEndpoint
{
    private readonly IPaymentGateway _gateway;

    public RefundOrderEndpoint(IPaymentGateway gateway)
    {
        _gateway = gateway;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, RefundOrderRequest request, [FromHeader(Name = "Idempotency-Key")] string? idempotencyKeyHeader,
                ClaimsPrincipal user, OrderPaymentService service, CancellationToken ct) =>
            {
                return await HandleAsync(orderId, request, idempotencyKeyHeader, CallerIdentity.BuyerId(user), service, ct);
            })
            .Produces<RefundOrderResponse>(StatusCodes.Status201Created)
            .Produces<RefundOrderResponse>()
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(int orderId, RefundOrderRequest request, string? idempotencyKeyHeader, string buyerId,
        OrderPaymentService service, CancellationToken ct)
    {
        var key = string.IsNullOrWhiteSpace(request.IdempotencyKey) ? idempotencyKeyHeader : request.IdempotencyKey;
        var outcome = await service.RefundAsync(buyerId, orderId, request.Amount, key?.Trim() ?? string.Empty, ct);

        var response = new RefundOrderResponse(request.CorrelationId())
        {
            RefundId = outcome.Refund.ProviderRefundId,
            OrderId = outcome.Order.Id,
            Refund = OrderMapping.ToDto(outcome.Refund),
            Order = OrderMapping.ToDto(outcome.Order, outcome.Payment, _gateway.Currency),
        };

        // 201 for a new refund; 200 when the key repeats an earlier one (nothing is refunded again).
        return outcome.Created
            ? Results.Created($"api/orders/{orderId}/refunds/{response.RefundId}", response)
            : Results.Ok(response);
    }
}

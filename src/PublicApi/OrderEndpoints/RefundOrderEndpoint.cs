using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class RefundOrderEndpoint : IEndpoint<IResult, RefundOrderRequest, IOrderPaymentService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public RefundOrderEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, RefundOrderRequest? request, [FromServices] IOrderPaymentService service) =>
            {
                var body = request ?? new RefundOrderRequest();
                body.OrderId = orderId;
                return await HandleAsync(body, service);
            })
            .Produces<RefundOrderResponse>()
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(RefundOrderRequest request, IOrderPaymentService service)
    {
        var httpContext = _httpContextAccessor.HttpContext;
        var buyerId = httpContext!.User.GetUserId();
        var idempotencyKey = request.IdempotencyKey;
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            idempotencyKey = httpContext.Request.Headers["Idempotency-Key"].FirstOrDefault();
        }

        var (order, refund) = await service.RefundOrderAsync(new RefundOrderCommand
        {
            OrderId = request.OrderId,
            BuyerId = buyerId,
            Amount = request.Amount,
            IdempotencyKey = idempotencyKey ?? string.Empty,
            Note = request.Note
        }, httpContext.RequestAborted);

        var dto = PaymentDtoMapper.ToDto(order);
        var refundDto = PaymentDtoMapper.ToDto(refund);
        var response = new RefundOrderResponse(request.CorrelationId())
        {
            RefundId = refund.PayPalRefundId,
            RefundRecordId = refund.Id,
            OrderId = order.Id,
            Amount = refund.Amount,
            Currency = refund.Currency,
            Status = refund.Status,
            RefundedAmount = order.RefundedAmount,
            RemainingRefundableAmount = order.RefundableAmount,
            PaymentStatus = dto.PaymentStatus,
            Refund = refundDto,
            Order = dto
        };
        return Results.Created($"api/orders/{order.Id}/refunds/{refund.PayPalRefundId}", response);
    }
}

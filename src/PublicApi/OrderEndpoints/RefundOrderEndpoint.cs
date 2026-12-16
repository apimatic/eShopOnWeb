using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class RefundOrderEndpoint : IEndpoint<IResult, RefundOrderRequest, IPaymentService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public RefundOrderEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, RefundOrderRequest request, IPaymentService paymentService) =>
            {
                request.OrderId = orderId;
                return await HandleAsync(request, paymentService);
            })
            .Produces<RefundResponse>()
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(RefundOrderRequest request, IPaymentService paymentService)
    {
        var httpContext = _httpContextAccessor.HttpContext;
        var buyerId = httpContext?.User.GetRequiredCallerIdentity()
            ?? throw new PaymentOperationException(401, "UNAUTHENTICATED", "A signed-in shopper is required.");

        var amount = JsonRequestHelpers.ParseOptionalDecimal(request.Amount, "amount");
        var idempotencyKey = request.IdempotencyKey;
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            idempotencyKey = httpContext?.Request.Headers["Idempotency-Key"].FirstOrDefault()
                ?? httpContext?.Request.Headers["PayPal-Request-Id"].FirstOrDefault();
        }

        var note = !string.IsNullOrWhiteSpace(request.NoteToPayer)
            ? request.NoteToPayer
            : request.Reason;

        var result = await paymentService.RefundOrderAsync(
            buyerId,
            request.OrderId,
            amount,
            idempotencyKey ?? string.Empty,
            note);

        var orderResponse = OrderResponseMapper.Map(new OrderWithRefunds(result.Order, result.Refunds));
        var response = new RefundResponse
        {
            OrderId = result.Order.Id,
            RefundId = result.Refund.PayPalRefundId,
            PayPalRefundId = result.Refund.PayPalRefundId,
            Amount = result.Refund.Amount,
            Currency = result.Refund.Currency,
            Status = result.Refund.Status,
            RefundStatus = result.Refund.Status,
            IdempotencyKey = result.Refund.IdempotencyKey,
            Note = result.Refund.Note,
            OrderStatus = result.Order.Status.ToString(),
            TotalRefundedAmount = result.Order.RefundedAmount,
            RemainingRefundableAmount = result.Order.RemainingRefundableAmount(),
            Order = orderResponse
        };

        return Results.Ok(response);
    }
}

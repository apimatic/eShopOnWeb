using System.Globalization;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Payments;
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
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (RefundOrderRequest request, IOrderPaymentService orderPaymentService) =>
            {
                return await HandleAsync(request, orderPaymentService);
            })
            .Produces<RefundOrderResponse>()
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(RefundOrderRequest request, IOrderPaymentService orderPaymentService)
    {
        var routeValue = _httpContextAccessor.HttpContext?.Request.RouteValues["orderId"]?.ToString();
        if (!int.TryParse(routeValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var orderId))
        {
            throw new PaymentOperationException(400, "A valid orderId route value is required.");
        }

        var idempotencyKey = request.IdempotencyKey;
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            idempotencyKey = _httpContextAccessor.HttpContext?.Request.Headers["Idempotency-Key"].ToString();
        }

        var result = await orderPaymentService.RefundOrderAsync(orderId, request.Amount, idempotencyKey ?? string.Empty, request.Note, default);
        var order = result.Order;
        var refund = result.Refund;
        var response = new RefundOrderResponse(request.CorrelationId())
        {
            RefundId = refund.PayPalRefundId,
            OrderId = order.Id,
            Amount = refund.Amount,
            Currency = refund.Currency,
            Status = refund.Status ?? string.Empty,
            PaymentStatus = order.PaymentStatus.ToString(),
            CapturedAmount = order.CapturedAmount ?? 0m,
            RefundedAmount = order.RefundedAmount,
            RemainingRefundableAmount = order.RemainingRefundableAmount(),
            IdempotencyKey = refund.IdempotencyKey,
            AlreadyProcessed = result.AlreadyProcessed,
            CreatedAt = refund.CreatedAt
        };

        return result.AlreadyProcessed
            ? Results.Ok(response)
            : Results.Created($"api/orders/{orderId}/refunds/{refund.Id}", response);
    }
}

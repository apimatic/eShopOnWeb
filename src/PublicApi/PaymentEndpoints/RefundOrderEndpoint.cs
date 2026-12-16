using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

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
            (int orderId, RefundOrderRequest? request, IPaymentService paymentService) =>
            {
                request ??= new RefundOrderRequest();
                request.OrderId = orderId;
                return await HandleAsync(request, paymentService);
            })
            .Produces<OrderActionResponse>()
            .WithTags("OrderPaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(RefundOrderRequest request, IPaymentService paymentService)
    {
        var httpContext = _httpContextAccessor.HttpContext;
        var user = httpContext?.User;
        var buyerId = user.GetBuyerId();
        var isAdmin = user.IsAdministrator();
        var cancellationToken = httpContext?.RequestAborted ?? default;

        var headers = httpContext?.Request.Headers;
        var idempotencyKey = request.IdempotencyKey;
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            idempotencyKey = headers?["Idempotency-Key"].FirstOrDefault()
                ?? headers?["X-Idempotency-Key"].FirstOrDefault()
                ?? headers?["PayPal-Request-Id"].FirstOrDefault();
        }

        var command = new RefundOrderCommand
        {
            Amount = request.Amount,
            IdempotencyKey = idempotencyKey ?? string.Empty,
            Note = request.Note ?? request.Reason
        };

        var result = await paymentService.RefundOrderAsync(buyerId, isAdmin, request.OrderId, command, cancellationToken);
        var response = new OrderActionResponse(request.CorrelationId());
        PaymentDtoMapper.PopulateOrderAction(response, result.Order);
        response.RefundId = result.Refund.PayPalRefundId;
        response.RefundAmount = result.Refund.Amount;
        response.Refund = PaymentDtoMapper.ToDto(result.Refund);
        return Results.Ok(response);
    }
}

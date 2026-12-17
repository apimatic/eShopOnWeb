using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class RefundOrderEndpoint : IEndpoint<IResult, RefundRequest>
{
    private readonly PaymentService _paymentService;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public RefundOrderEndpoint(PaymentService paymentService, IHttpContextAccessor httpContextAccessor)
    {
        _paymentService = paymentService;
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (int orderId, RefundRequest request) =>
            {
                request.OrderId = orderId;
                return await HandleAsync(request);
            })
            .Produces<RefundOperationResult>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(RefundRequest request)
    {
        var buyerId = PaymentEndpointHelpers.GetBuyerId(_httpContextAccessor.HttpContext);
        var httpContext = _httpContextAccessor.HttpContext;

        var idempotencyKey = request.IdempotencyKey;
        if (string.IsNullOrWhiteSpace(idempotencyKey) && httpContext != null)
        {
            idempotencyKey = httpContext.Request.Headers["Idempotency-Key"].FirstOrDefault()
                ?? httpContext.Request.Headers["X-Idempotency-Key"].FirstOrDefault();
        }

        var result = await _paymentService.RefundOrderAsync(
            buyerId,
            request.OrderId,
            request.Amount,
            idempotencyKey ?? string.Empty,
            request.NoteToPayer ?? request.Reason,
            PaymentEndpointHelpers.GetCancellationToken(httpContext));
        return Results.Ok(result);
    }
}

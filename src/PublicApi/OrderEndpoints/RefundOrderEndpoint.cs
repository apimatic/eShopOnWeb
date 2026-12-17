using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models;
using Microsoft.eShopWeb.PublicApi.PaymentEndpoints;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class RefundOrderEndpoint : IEndpoint<IResult, RefundOrderRequest>
{
    private readonly IPaymentService _paymentService;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public RefundOrderEndpoint(IPaymentService paymentService, IHttpContextAccessor httpContextAccessor)
    {
        _paymentService = paymentService;
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/refunds",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                    (int orderId, RefundOrderRequest? request) =>
                {
                    request ??= new RefundOrderRequest();
                    request.OrderId = orderId;
                    return await HandleAsync(request);
                })
            .Produces<RefundOrderResponse>()
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(RefundOrderRequest request)
    {
        var httpContext = _httpContextAccessor.HttpContext;
        var username = httpContext?.User.GetRequiredUsername();
        var cancellationToken = httpContext?.RequestAborted ?? default;

        var idempotencyKey = request.IdempotencyKey;
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            idempotencyKey = httpContext.GetHeaderValue("Idempotency-Key")
                ?? httpContext.GetHeaderValue("PayPal-Request-Id");
        }

        var result = await _paymentService.RefundOrderAsync(username!, request.OrderId, new RefundOrderInput
        {
            Amount = request.Amount,
            IdempotencyKey = idempotencyKey,
            Reason = request.Reason ?? request.NoteToPayer
        }, cancellationToken);

        return Results.Ok(RefundOrderResponse.FromResult(result, request.CorrelationId()));
    }
}

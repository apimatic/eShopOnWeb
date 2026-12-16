using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderPaymentEndpoints;

public class RefundOrderEndpoint : IEndpoint<IResult, int, RefundOrderRequest, HttpContext>
{
    private readonly IPaymentService _paymentService;

    public RefundOrderEndpoint(IPaymentService paymentService)
    {
        _paymentService = paymentService;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int orderId, RefundOrderRequest request, HttpContext httpContext) =>
                await HandleAsync(orderId, request, httpContext))
            .Produces<RefundOrderResponse>(StatusCodes.Status201Created)
            .WithTags("OrderPaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(int orderId, RefundOrderRequest request, HttpContext httpContext)
    {
        var ownerId = EndpointIdentity.GetCallerId(httpContext);
        var idempotencyKey = request.IdempotencyKey ?? request.Key;
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            idempotencyKey = httpContext.Request.Headers["Idempotency-Key"].FirstOrDefault() ??
                             httpContext.Request.Headers["X-Idempotency-Key"].FirstOrDefault();
        }

        var note = request.Note ?? request.Reason ?? request.NoteToPayer;
        var refund = await _paymentService.RefundOrderAsync(ownerId, orderId, request.Amount,
            idempotencyKey ?? string.Empty, note, httpContext.RequestAborted);

        var response = new RefundOrderResponse
        {
            RefundId = refund.Id,
            PayPalRefundId = refund.PayPalRefundId,
            OrderId = orderId,
            Amount = refund.Amount,
            Currency = refund.Currency,
            Status = refund.Status,
            IdempotencyKey = refund.IdempotencyKey,
            Note = refund.Note,
            CreatedAt = refund.CreatedAt
        };
        return Results.Created($"/api/orders/{orderId}/refunds/{refund.Id}", response);
    }
}

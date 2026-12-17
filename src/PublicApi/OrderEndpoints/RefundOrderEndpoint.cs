using System.IO;
using System.Linq;
using System.Text.Json;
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
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (int orderId, HttpContext httpContext, IPaymentService paymentService) =>
            {
                RefundOrderRequest? request = null;
                string bodyText;
                using (var reader = new StreamReader(httpContext.Request.Body))
                {
                    bodyText = await reader.ReadToEndAsync();
                }

                if (!string.IsNullOrWhiteSpace(bodyText))
                {
                    try
                    {
                        request = JsonSerializer.Deserialize<RefundOrderRequest>(
                            bodyText,
                            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    }
                    catch (JsonException ex)
                    {
                        throw new PaymentOperationException(400, "INVALID_REQUEST_BODY", "The refund request body is not valid JSON.", ex);
                    }
                }

                request ??= new RefundOrderRequest();
                request.OrderId = orderId;
                if (string.IsNullOrWhiteSpace(request.IdempotencyKey))
                {
                    request.IdempotencyKey = httpContext.Request.Headers["Idempotency-Key"].FirstOrDefault()
                                             ?? httpContext.Request.Headers["IdempotencyKey"].FirstOrDefault()
                                             ?? httpContext.Request.Headers["X-Idempotency-Key"].FirstOrDefault()
                                             ?? httpContext.Request.Headers["PayPal-Request-Id"].FirstOrDefault();
                }

                return await HandleAsync(request, paymentService);
            })
            .Produces<RefundResponse>()
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(RefundOrderRequest request, IPaymentService paymentService)
    {
        var buyerId = PaymentEndpointMapping.GetCallerIdentity(_httpContextAccessor.HttpContext!);
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentOperationException(401, "IDENTITY_REQUIRED", "A signed-in shopper identity is required.");
        }

        var reason = string.IsNullOrWhiteSpace(request.Reason) ? request.NoteToPayer : request.Reason;
        var (order, refund) = await paymentService.RefundOrderAsync(
            buyerId,
            request.OrderId,
            request.Amount,
            request.IdempotencyKey ?? string.Empty,
            reason);

        var response = new RefundResponse
        {
            RefundId = refund.PayPalRefundId,
            PaymentRefundId = refund.Id,
            OrderId = order.Id,
            Status = refund.Status,
            Amount = refund.Amount,
            Currency = refund.Currency,
            TotalRefunded = CardNormalizer.RoundMoney(order.Payment?.RefundedAmount() ?? refund.Amount),
            OrderStatus = order.Status,
            PaymentStatus = order.Payment?.Status ?? string.Empty,
            IdempotencyKey = refund.IdempotencyKey,
            Reason = refund.NoteToPayer,
            CreatedAt = refund.CreatedAt
        };

        return Results.Ok(response);
    }
}
